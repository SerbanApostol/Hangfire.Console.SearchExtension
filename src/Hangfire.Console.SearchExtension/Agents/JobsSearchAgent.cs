using Hangfire.Common;
using Hangfire.Storage;
using Hangfire.Storage.Monitoring;
using Newtonsoft.Json;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace Hangfire.Console.SearchExtension.Agents
{
    /// <summary>
    /// Provides incremental updates for a console. 
    /// </summary>
    internal static partial class JobsSearchAgent
    {
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// Maximum number of search results kept in one cache window. When the user pages past the end of
        /// a window, the search continues and the next window of this many results is cached.
        /// </summary>
        public const int CacheWindowSize = 10000;

        /// <summary>
        /// Maximum number of results kept in memory across all cached searches. When exceeded, the least recently
        /// used windows are dropped (and recomputed if someone pages back to them).
        /// </summary>
        private const int MaxCachedResults = 80000;
        private const int MaxCachedSearches = 20;
        private static readonly TimeSpan CacheSlidingExpiration = TimeSpan.FromMinutes(10);
        private static readonly ConcurrentDictionary<string, CachedSearch> SearchCache = new ConcurrentDictionary<string, CachedSearch>();

        // Expired searches are removed by this timer, so memory is released even when nobody searches again.
        // Kept in a static field so it is not garbage collected.
        private static readonly Timer SweepTimer = new Timer(_ => Sweep(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

        private static void Sweep()
        {
            try
            {
                RemoveStaleSearches();
                EnforceResultCap();
            }
            catch
            {
                // A failed sweep must never take down the process from a timer thread; the next one retries.
            }
        }

        private static void EnforceResultCap()
        {
            var loadedWindows = SearchCache.Values.SelectMany(s => s.LoadedWindows()).ToList();
            var total = loadedWindows.Sum(w => w.LoadedCount);
            if (total <= MaxCachedResults)
                return;

            foreach (var window in loadedWindows.OrderBy(w => w.LastAccessTicks))
            {
                if (total <= MaxCachedResults)
                    break;
                total -= window.Evict();
            }
        }

        /// <summary>
        /// Returns the cache window containing result number <paramref name="from"/>.
        /// A fresh search (no paging) always discards the cached results and searches again.
        /// </summary>
        public static SearchWindow GetFilteredJobs(string jobRunId, string jobName, string jobConsoleContent, string jobStartTime, string jobEndTime, int from, bool isFreshSearch)
        {
            if (!string.IsNullOrEmpty(jobRunId))
            {
                var singleResult = new List<JobDto>();
                var job = GetRecurringJobName(jobRunId);
                if (job != null)
                    singleResult.Add(new JobDto { JobRunId = jobRunId, Job = job });
                return new SearchWindow(0, singleResult, false);
            }

            var criteria = new SearchCriteria(jobName, jobConsoleContent, jobStartTime, jobEndTime);
            if (!criteria.HasAnyFilter)
                return new SearchWindow(0, new List<JobDto>(), false);

            RemoveStaleSearches();
            var search = isFreshSearch
                ? SearchCache.AddOrUpdate(criteria.CacheKey, _ => new CachedSearch(criteria), (_, __) => new CachedSearch(criteria))
                : SearchCache.GetOrAdd(criteria.CacheKey, _ => new CachedSearch(criteria));
            var window = search.GetWindow(Math.Max(from, 0) / CacheWindowSize);
            EnforceResultCap();
            return window;
        }

        private static void RemoveStaleSearches()
        {
            var expiredBefore = DateTime.UtcNow - CacheSlidingExpiration;
            foreach (var entry in SearchCache.Where(e => e.Value.LastAccessUtc < expiredBefore).ToList())
            {
                SearchCache.TryRemove(entry.Key, out _);
            }

            // Bound memory: drop the least recently used searches
            var surplus = SearchCache.Count - MaxCachedSearches;
            if (surplus > 0)
            {
                foreach (var entry in SearchCache.OrderBy(e => e.Value.LastAccessUtc).Take(surplus).ToList())
                {
                    SearchCache.TryRemove(entry.Key, out _);
                }
            }
        }

        /// <summary>
        /// A job to scan, with the timestamp of its latest state as already reported by the monitoring list
        /// (free to read, no extra storage call). The latest state is never older than any "Processing" entry
        /// in the job's history, so it can safely rule jobs out of a start-time filter.
        /// </summary>
        private struct JobRef
        {
            public JobRef(string id, DateTime? lastStateAt)
            {
                Id = id;
                LastStateAt = lastStateAt;
            }

            public string Id { get; }
            public DateTime? LastStateAt { get; }
        }

        private static JobRef[] ListJobIdsToFilter()
        {
            var monitor = JobStorage.Current.GetMonitoringApi();
            var seen = new HashSet<string>();
            var result = new List<JobRef>();

            void AddAll<T>(IEnumerable<KeyValuePair<string, T>> jobs, Func<T, DateTime?> lastStateAt)
            {
                foreach (var kvp in jobs)
                {
                    // Some lists contain null entries for jobs that expired while being listed
                    if (seen.Add(kvp.Key))
                        result.Add(new JobRef(kvp.Key, kvp.Value == null ? null : lastStateAt(kvp.Value)));
                }
            }

            AddAll(monitor.FailedJobs(0, int.MaxValue), j => j.FailedAt);
            AddAll(monitor.SucceededJobs(0, int.MaxValue), j => j.SucceededAt);
            AddAll(monitor.DeletedJobs(0, int.MaxValue), j => j.DeletedAt);
            AddAll(monitor.ProcessingJobs(0, int.MaxValue), j => j.StartedAt);
            foreach (var queue in monitor.Queues())
                AddAll(monitor.EnqueuedJobs(queue.Name, 0, int.MaxValue), j => j.EnqueuedAt);

            return result.ToArray();
        }

        private static Job GetRecurringJobName(string jobRunId)
        {
            Job result = null;
            using (var connection = JobStorage.Current.GetReadOnlyConnection())
            {
                result = connection.GetJobData(jobRunId)?.Job;
            }
            return result;
        }

        /// <summary>
        /// Scans <paramref name="jobIds"/> from <paramref name="startIndex"/> and collects up to <see cref="CacheWindowSize"/> matching jobs
        /// (starting with <paramref name="carriedOver"/>, if any). The first match beyond the window is not added; it is
        /// kept as the overflow, which proves that more results exist and becomes the first item of the next window.
        /// </summary>
        private static CachedWindow ComputeWindow(SearchCriteria criteria, JobRef[] jobIds, int windowStart, int startIndex, JobDto carriedOver)
        {
            var windowItems = new List<JobDto>();
            if (carriedOver != null)
                windowItems.Add(carriedOver);
            JobDto overflow = null;
            var nextIndex = jobIds.Length;

            string jobName = criteria.JobName;
            string jobConsoleContent = criteria.ConsoleContent;
            bool hasStartFilter = criteria.HasStartFilter;
            DateTime startTime = criteria.StartTime;
            bool hasEndFilter = criteria.HasEndFilter;
            DateTime endTime = criteria.EndTime;

            if (!string.IsNullOrWhiteSpace(jobConsoleContent) || !string.IsNullOrWhiteSpace(jobName) || hasStartFilter || hasEndFilter)
            {
                var monitor = JobStorage.Current.GetMonitoringApi();
                using (var connection = JobStorage.Current.GetReadOnlyConnection())
                {
                    for (var index = startIndex; index < jobIds.Length; index++)
                    {
                        var jobId = jobIds[index].Id;

                        // Cheap rejections first, so the expensive JobDetails call (job data + parameters + full
                        // state history) is only made for jobs that can still match.
                        // A job whose latest state is older than the start time has no later "Processing" entry.
                        if (hasStartFilter && jobIds[index].LastStateAt.HasValue && jobIds[index].LastStateAt.Value < startTime)
                            continue;
                        if (!string.IsNullOrWhiteSpace(jobName))
                        {
                            var recurringJobName = connection.GetJobParameter(jobId, "RecurringJobId");
                            if (recurringJobName == null || !recurringJobName.Contains(jobName))
                                continue;
                        }

                        bool loadedJobDetails = false;
                        JobDetailsDto jobDetails = null;
                        void LoadDetails()
                        {
                            if (!loadedJobDetails)
                            {
                                jobDetails = monitor.JobDetails(jobId);
                                loadedJobDetails = true;
                            }
                        }
                        if (hasStartFilter)
                        {
                            LoadDetails();
                            if (jobDetails == null)
                                continue; // expired since the snapshot was taken
                            if (!jobDetails.History.Any(s => s.StateName == "Processing" && s.CreatedAt >= startTime))
                                continue;
                        }
                        if (hasEndFilter)
                        {
                            LoadDetails();
                            if (jobDetails == null)
                                continue; // expired since the snapshot was taken
                            if (jobDetails.History.Any(s => s.StateName == "Succeeded" || s.StateName == "Failed" || s.StateName == "Deleted"))
                            {
                                if (!jobDetails.History.Any(s => (s.StateName == "Succeeded" || s.StateName == "Failed" || s.StateName == "Deleted") && s.CreatedAt <= endTime))
                                    continue;
                            }
                            else if (!jobDetails.History.Any(s => s.StateName == "Processing" && s.CreatedAt <= endTime))
                            {
                                continue;
                            }
                        }
                        string messageContainingText = null;
                        if (!string.IsNullOrWhiteSpace(jobConsoleContent))
                        {
                            LoadDetails();
                            if (jobDetails == null)
                                continue; // expired since the snapshot was taken
                            var needle = jobConsoleContent.ToLowerInvariant();
                            foreach (var state in jobDetails.History.Where(s => s.StateName == "Processing"))
                            {
                                if ((!hasStartFilter || state.CreatedAt >= startTime)
                                    && (!hasEndFilter || state.CreatedAt <= endTime))
                                {
                                    // search console text
                                    if (connection is JobStorageConnection jobStorageConnection)
                                    {
                                        DateTime timestampTime = JobHelper.DeserializeDateTime(state.Data["StartedAt"]);
                                        #region Calculate console id
                                        var buffer = new char[11 + jobId.Length];

                                        var timestamp = (long)(timestampTime - Epoch).TotalMilliseconds;
                                        for (var i = 0; i < 11; i++, timestamp >>= 4)
                                        {
                                            var c = timestamp & 0x0F;
                                            buffer[i] = (c < 10) ? (char)(c + '0') : (char)(c - 10 + 'a');
                                        }

                                        jobId.CopyTo(0, buffer, 11, jobId.Length);
                                        #endregion
                                        var consoleId = new string(buffer);
                                        #region Read console lines and search messages
                                        var items = jobStorageConnection.GetRangeFromSet($"console:{consoleId}", 0, int.MaxValue - 1);
                                        var useOldKeys = false;
                                        if (items == null || items.Count == 0)
                                        {
                                            // Read operations should be backwards compatible and use
                                            // old keys, if new one don't contain any data.
                                            items = jobStorageConnection.GetRangeFromSet(consoleId, 0, int.MaxValue - 1);
                                            useOldKeys = true;
                                        }

                                        foreach (var item in items)
                                        {
                                            var consoleLine = SerializationHelper.Deserialize<ConsoleLine>(item);
                                            if (consoleLine.IsReference)
                                            {
                                                if (useOldKeys)
                                                {
                                                    try
                                                    {
                                                        consoleLine.Message = jobStorageConnection.GetValueFromHash(consoleId, consoleLine.Message);
                                                    }
                                                    catch
                                                    {
                                                        // This may happen, when using Hangfire.Redis storage and having
                                                        // background job, whose console session was stored using old key
                                                        // format.
                                                    }
                                                }
                                                else
                                                {
                                                    consoleLine.Message = jobStorageConnection.GetValueFromHash($"console:refs:{consoleId}", consoleLine.Message);
                                                }

                                                consoleLine.IsReference = false;
                                            }
                                            if (!string.IsNullOrWhiteSpace(consoleLine.Message) && consoleLine.Message.ToLowerInvariant().Contains(needle))
                                            {
                                                messageContainingText = consoleLine.Message;
                                                break;
                                            }
                                        }
                                        if (!string.IsNullOrEmpty(messageContainingText))
                                        {
                                            break;
                                        }
                                        #endregion
                                    }
                                }
                            }
                            if (string.IsNullOrEmpty(messageContainingText))
                            {
                                foreach (var state in jobDetails.History.Where(s => s.StateName == "Failed"))
                                {
                                    if ((!hasStartFilter || state.CreatedAt >= startTime)
                                        && (!hasEndFilter || state.CreatedAt <= endTime))
                                    {
                                        // search exception on fail
                                        if (state.Data.TryGetValue("ExceptionDetails", out string exceptionText) && exceptionText.ToLowerInvariant().Contains(needle))
                                        {
                                            messageContainingText = exceptionText;
                                            break;
                                        }
                                    }
                                }
                            }
                            if (string.IsNullOrEmpty(messageContainingText))
                                continue;
                        }

                        //recurringJobName = recurringJobName.Replace("\"", "");
                        var matchedJob = new JobDto { JobRunId = jobId, /*JobName = recurringJobName,*/ ConsoleLineForContext = messageContainingText, Job = jobDetails.Job, EndTime = jobDetails.History.Max(s => s.CreatedAt) };
                        if (windowItems.Count >= CacheWindowSize)
                        {
                            overflow = matchedJob;
                            nextIndex = index + 1;
                            break;
                        }
                        windowItems.Add(matchedJob);
                    }
                }
            }
            return new CachedWindow(windowStart, windowItems, nextIndex, overflow);
        }

        /// <summary>
        /// One page-of-pages of results, as handed to the dashboard page.
        /// </summary>
        public sealed class SearchWindow
        {
            public SearchWindow(int start, List<JobDto> items, bool hasMore)
            {
                Start = start;
                Items = items;
                HasMore = hasMore;
            }

            /// <summary>Index (in the whole result set) of the first item.</summary>
            public int Start { get; }
            public List<JobDto> Items { get; }
            /// <summary>True if the search found more results beyond this window.</summary>
            public bool HasMore { get; }
        }

        private sealed class CachedWindow
        {
            private List<JobDto> _items;
            private long _lastAccessTicks = DateTime.UtcNow.Ticks;

            public CachedWindow(int start, List<JobDto> items, int nextIndex, JobDto overflow)
            {
                Start = start;
                _items = items;
                NextIndex = nextIndex;
                Overflow = overflow;
            }

            public int Start { get; }
            /// <summary>The results, or null after the window was evicted to save memory.</summary>
            public List<JobDto> Items => Volatile.Read(ref _items);
            /// <summary>Position in the job id snapshot where the next window continues scanning.</summary>
            public int NextIndex { get; }
            /// <summary>First match beyond this window; null when the search is exhausted.</summary>
            public JobDto Overflow { get; }
            public bool HasMore => Overflow != null;

            public int LoadedCount => Items?.Count ?? 0;
            public long LastAccessTicks => Interlocked.Read(ref _lastAccessTicks);

            public void Load(List<JobDto> items)
            {
                Volatile.Write(ref _items, items);
            }

            public void Touch()
            {
                Interlocked.Exchange(ref _lastAccessTicks, DateTime.UtcNow.Ticks);
            }

            /// <summary>Drops the results from memory; returns how many were dropped.</summary>
            public int Evict()
            {
                return Interlocked.Exchange(ref _items, null)?.Count ?? 0;
            }
        }

        /// <summary>
        /// The cached state of one search: a snapshot of the job ids plus the windows computed so far.
        /// Expires (sliding) when nobody touches it for <see cref="CacheSlidingExpiration"/>.
        /// </summary>
        private sealed class CachedSearch
        {
            private readonly SearchCriteria _criteria;
            private readonly object _computeLock = new object();
            private readonly object _listLock = new object();
            private readonly List<CachedWindow> _windows = new List<CachedWindow>();
            private JobRef[] _jobIds;
            private bool _usesSqlServer;
            private long _lastAccessTicks = DateTime.UtcNow.Ticks;

            public CachedSearch(SearchCriteria criteria)
            {
                _criteria = criteria;
            }

            public DateTime LastAccessUtc => new DateTime(Interlocked.Read(ref _lastAccessTicks), DateTimeKind.Utc);

            /// <summary>The windows that currently hold results in memory (safe to call while the search is computing).</summary>
            public List<CachedWindow> LoadedWindows()
            {
                lock (_listLock)
                {
                    return _windows.Where(w => w.Items != null).ToList();
                }
            }

            public SearchWindow GetWindow(int windowIndex)
            {
                lock (_computeLock)
                {
                    Touch();
                    try
                    {
                        return GetWindowCore(windowIndex);
                    }
                    catch (Exception) when (_usesSqlServer)
                    {
                        // The SQL Server fast path failed (permissions, unexpected schema, ...): switch it off
                        // and redo this search from scratch with the generic, storage-agnostic path.
                        DisableSqlServerFastPath();
                        _usesSqlServer = false;
                        _jobIds = null;
                        lock (_listLock)
                        {
                            _windows.Clear();
                        }
                        return GetWindowCore(windowIndex);
                    }
                }
            }

            private SearchWindow GetWindowCore(int windowIndex)
            {
                if (_windows.Count == 0 && _jobIds == null)
                    _usesSqlServer = IsSqlServerFastPathAvailable();

                // With SQL Server, searches without a console text filter are computed entirely in SQL.
                // Console text searches still read each candidate job's console, but only the candidates
                // that SQL already narrowed down by name / start / end.
                var computedInSql = _usesSqlServer && string.IsNullOrWhiteSpace(_criteria.ConsoleContent);
                if (!computedInSql && _jobIds == null)
                    _jobIds = _usesSqlServer ? ListJobIdsFromSqlServer(_criteria) : ListJobIdsToFilter();

                // Windows are computed in order, because each one continues where the previous one stopped.
                while (_windows.Count <= windowIndex && (_windows.Count == 0 || _windows[_windows.Count - 1].HasMore))
                {
                    var previous = _windows.Count == 0 ? null : _windows[_windows.Count - 1];
                    var computed = ComputeWindowFor(computedInSql, _windows.Count * CacheWindowSize, previous);
                    lock (_listLock)
                    {
                        _windows.Add(computed);
                    }
                }

                // Asking beyond the last window yields the last one
                var index = Math.Min(windowIndex, _windows.Count - 1);
                var window = _windows[index];
                var items = window.Items;
                if (items == null)
                {
                    // Evicted to save memory: scan again from where the previous window stopped
                    var before = index == 0 ? null : _windows[index - 1];
                    items = ComputeWindowFor(computedInSql, window.Start, before).Items;
                    window.Load(items);
                }

                window.Touch();
                Touch();
                return new SearchWindow(window.Start, items, window.HasMore);
            }

            private CachedWindow ComputeWindowFor(bool computedInSql, int windowStart, CachedWindow previous)
            {
                return computedInSql
                    ? ComputeWindowFromSqlServer(_criteria, windowStart, previous?.Overflow)
                    : ComputeWindow(_criteria, _jobIds, windowStart, previous?.NextIndex ?? 0, previous?.Overflow);
            }

            private void Touch()
            {
                Interlocked.Exchange(ref _lastAccessTicks, DateTime.UtcNow.Ticks);
            }
        }

        private sealed class SearchCriteria
        {
            public SearchCriteria(string jobName, string consoleContent, string jobStartTime, string jobEndTime)
            {
                JobName = jobName;
                ConsoleContent = consoleContent;

                // The page sends UTC timestamps (ISO 8601), the same as Hangfire's state history.
                const DateTimeStyles utcStyles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
                HasStartFilter = DateTime.TryParse(jobStartTime, CultureInfo.InvariantCulture, utcStyles, out var startTime);
                StartTime = startTime;
                HasEndFilter = DateTime.TryParse(jobEndTime, CultureInfo.InvariantCulture, utcStyles, out var endTime);
                EndTime = endTime;
            }

            public string JobName { get; }
            public string ConsoleContent { get; }
            public bool HasStartFilter { get; }
            public DateTime StartTime { get; }
            public bool HasEndFilter { get; }
            public DateTime EndTime { get; }

            public bool HasAnyFilter => !string.IsNullOrWhiteSpace(ConsoleContent) || !string.IsNullOrWhiteSpace(JobName) || HasStartFilter || HasEndFilter;

            public string CacheKey => string.Join("\u001f", JobName ?? "", ConsoleContent ?? "",
                HasStartFilter ? StartTime.Ticks.ToString(CultureInfo.InvariantCulture) : "",
                HasEndFilter ? EndTime.Ticks.ToString(CultureInfo.InvariantCulture) : "");
        }

        public class JobDto
        {
            public string JobRunId { get; set; }
            //public string JobName { get; set; }
            public string ConsoleLineForContext { get; set; }
            public DateTime? EndTime { get; set; }
            public Job Job { get; set; }
        }

        internal class ConsoleLine
        {
            /// <summary>
            /// Time offset since console timestamp in fractional seconds
            /// </summary>
            [JsonProperty("t", Required = Required.Always)]
            public double TimeOffset { get; set; }

            /// <summary>
            /// True if <see cref="Message"/> is a Hash reference.
            /// </summary>
            [JsonProperty("r", DefaultValueHandling = DefaultValueHandling.Ignore)]
            public bool IsReference { get; set; }

            /// <summary>
            /// Message text, or message reference, or progress bar id
            /// </summary>
            [JsonProperty("s", Required = Required.Always)]
            public string Message { get; set; }

            /// <summary>
            /// Text color for this message
            /// </summary>
            [JsonProperty("c", DefaultValueHandling = DefaultValueHandling.Ignore)]
            public string TextColor { get; set; }

            /// <summary>
            /// Value update for a progress bar
            /// </summary>
            [JsonProperty("p", DefaultValueHandling = DefaultValueHandling.Ignore)]
            public double? ProgressValue { get; set; }

            /// <summary>
            /// Optional name for a progress bar
            /// </summary>
            [JsonProperty("n", DefaultValueHandling = DefaultValueHandling.Ignore)]
            public string ProgressName { get; set; }
        }
    }
}

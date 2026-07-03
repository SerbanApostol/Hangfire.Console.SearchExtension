using Hangfire.Common;
using Hangfire.Storage;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Hangfire.Console.SearchExtension.Agents
{
    /// <summary>
    /// Provides incremental updates for a console. 
    /// </summary>
    internal static class JobsSearchAgent
    {
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static List<JobDto> GetFilteredJobs(string jobRunId, string jobName, string jobConsoleContent, string jobStartTime, string jobEndTime)
        {
            if (!string.IsNullOrEmpty(jobRunId))
            {
                var job = GetRecurringJobName(jobRunId);
                if (job == null)
                    return new List<JobDto>();
                return new List<JobDto> { new JobDto { JobRunId = jobRunId, Job = job } };
            }
            return ListMatchingJobs(jobName, jobConsoleContent, jobStartTime, jobEndTime);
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

        private static List<JobDto> ListMatchingJobs(string jobName, string jobConsoleContent, string jobStartTime, string jobEndTime)
        {
            var result = new List<JobDto>();

            var monitor = JobStorage.Current.GetMonitoringApi();
            var listOfJobIdsToFilter = monitor.FailedJobs(0, int.MaxValue).Select(kvp => kvp.Key)
                .Concat(monitor.SucceededJobs(0, int.MaxValue).Select(kvp => kvp.Key))
                .Concat(monitor.DeletedJobs(0, int.MaxValue).Select(kvp => kvp.Key))
                .Concat(monitor.ProcessingJobs(0, int.MaxValue).Select(kvp => kvp.Key))
                .Concat(monitor.Queues().SelectMany(q => monitor.EnqueuedJobs(q.Name, 0, int.MaxValue).Select(kvp => kvp.Key))).Distinct();

            bool hasStartFilter = DateTime.TryParse(jobStartTime, out var startTime);
            bool hasEndFilter = DateTime.TryParse(jobEndTime, out var endTime);
            if (!string.IsNullOrWhiteSpace(jobConsoleContent) || !string.IsNullOrWhiteSpace(jobName) || hasStartFilter || hasEndFilter)
            {
                using (var connection = JobStorage.Current.GetReadOnlyConnection())
                {
                    foreach (var jobId in listOfJobIdsToFilter)
                    {
                        var jobDetails = monitor.JobDetails(jobId);
                        jobDetails.Properties.TryGetValue("RecurringJobId", out string recurringJobName);
                        if (!string.IsNullOrWhiteSpace(jobName) && !recurringJobName.Contains(jobName))
                            continue;
                        if (hasStartFilter)
                        {
                            if (!jobDetails.History.Any(s => s.StateName == "Processing" && s.CreatedAt >= startTime))
                                continue;
                        }
                        if (hasEndFilter)
                        {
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
                                            if (!string.IsNullOrWhiteSpace(consoleLine.Message) && consoleLine.Message.ToLowerInvariant().Contains(jobConsoleContent.ToLowerInvariant()))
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
                                        if (state.Data.TryGetValue("ExceptionDetails", out string exceptionText) && exceptionText.ToLowerInvariant().Contains(jobConsoleContent.ToLowerInvariant()))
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
                        result.Add(new JobDto { JobRunId = jobId, /*JobName = recurringJobName,*/ ConsoleLineForContext = messageContainingText, Job = jobDetails.Job, EndTime = jobDetails.History.Max(s => s.CreatedAt) });
                    }
                }
            }
            return result;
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

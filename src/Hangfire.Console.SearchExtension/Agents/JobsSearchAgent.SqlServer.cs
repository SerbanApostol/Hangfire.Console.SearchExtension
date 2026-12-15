using Hangfire.Common;
using Hangfire.Storage;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace Hangfire.Console.SearchExtension.Agents
{
    /// <summary>
    /// Optional fast path for Hangfire.SqlServer storage. The generic path asks the storage about one job at a time;
    /// here the name / start / end filters run as a single set-based query against Hangfire's tables instead.
    /// Hangfire.SqlServer is not referenced: the storage is detected by type name and everything is reached through
    /// reflection and ADO.NET base classes. If anything about the storage is not as expected, or a query fails, the
    /// search silently falls back to the generic (storage-agnostic) path.
    /// </summary>
    internal static partial class JobsSearchAgent
    {
        private static volatile bool _sqlServerFastPathEnabled = true;

        /// <summary>
        /// Set from <c>UseHangfireJobSearch</c>. Also switched off at runtime if a fast-path query fails.
        /// </summary>
        public static bool UseSqlServerFastPath
        {
            get => _sqlServerFastPathEnabled;
            set => _sqlServerFastPathEnabled = value;
        }

        private const string RecurringJobIdParameter = "RecurringJobId";

        private static readonly object SqlAccessLock = new object();
        private static JobStorage _resolvedStorage;
        private static SqlServerAccess _sqlAccess;

        /// <summary>How to open connections to, and which schema is used by, the current SqlServerStorage.</summary>
        private sealed class SqlServerAccess
        {
            public Func<DbConnection> OpenConnection;
            public string Schema;
            public int CommandTimeoutSeconds;
        }

        private static SqlServerAccess GetSqlServerAccess()
        {
            if (!_sqlServerFastPathEnabled)
                return null;

            var storage = JobStorage.Current;
            if (storage == null)
                return null;

            lock (SqlAccessLock)
            {
                if (!ReferenceEquals(_resolvedStorage, storage))
                {
                    _sqlAccess = ResolveSqlServerAccess(storage);
                    _resolvedStorage = storage;
                }
                return _sqlAccess;
            }
        }

        private static SqlServerAccess ResolveSqlServerAccess(JobStorage storage)
        {
            try
            {
                var type = storage.GetType();
                if (type.FullName != "Hangfire.SqlServer.SqlServerStorage")
                    return null;

                const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                // A storage built around one shared, caller-owned connection must not have it disposed by us.
                var existing = type.GetField("_existingConnection", any)?.GetValue(storage);
                if (existing != null)
                    return null;

                var open = type.GetMethod("CreateAndOpenConnection", any, null, Type.EmptyTypes, null);
                if (open == null || !typeof(DbConnection).IsAssignableFrom(open.ReturnType))
                    return null;

                var options = type.GetProperty("Options", any)?.GetValue(storage)
                    ?? type.GetField("_options", any)?.GetValue(storage);
                var schema = options?.GetType().GetProperty("SchemaName")?.GetValue(options) as string;
                if (string.IsNullOrWhiteSpace(schema))
                    schema = "HangFire";

                var timeoutSeconds = 0;
                if (options?.GetType().GetProperty("CommandTimeout")?.GetValue(options) is TimeSpan commandTimeout)
                    timeoutSeconds = (int)Math.Min(commandTimeout.TotalSeconds, int.MaxValue);

                return new SqlServerAccess
                {
                    OpenConnection = () => (DbConnection)open.Invoke(storage, null),
                    Schema = schema,
                    CommandTimeoutSeconds = timeoutSeconds
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Called when a fast-path query fails, so the generic path is used from then on.</summary>
        private static void DisableSqlServerFastPath()
        {
            _sqlServerFastPathEnabled = false;
        }

        private static string Quote(string identifier)
        {
            return "[" + identifier.Replace("]", "]]") + "]";
        }

        /// <summary>
        /// Builds the WHERE clause mirroring the name / start / end filters of the generic path.
        /// Name matching is a case-sensitive ordinal "contains", like <see cref="string.Contains(string)"/>.
        /// </summary>
        private static string BuildWhere(SqlServerAccess access, SearchCriteria criteria, DbCommand command, long? maxJobIdExclusive)
        {
            var jobParameter = Quote(access.Schema) + "." + Quote("JobParameter");
            var state = Quote(access.Schema) + "." + Quote("State");

            var where = new StringBuilder();
            where.Append("j.[StateName] IN (N'Failed', N'Succeeded', N'Deleted', N'Processing', N'Enqueued')");

            if (!string.IsNullOrWhiteSpace(criteria.JobName))
            {
                var pattern = "%" + criteria.JobName.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[") + "%";
                AddParameter(command, "@name", DbType.String, pattern);
                where.Append($" AND EXISTS (SELECT 1 FROM {jobParameter} p WHERE p.[JobId] = j.[Id] AND p.[Name] = N'{RecurringJobIdParameter}'"
                    + " AND p.[Value] COLLATE Latin1_General_100_BIN2 LIKE @name ESCAPE N'\\')");
            }

            if (criteria.HasStartFilter)
            {
                AddParameter(command, "@start", DbType.DateTime, criteria.StartTime);
                where.Append($" AND EXISTS (SELECT 1 FROM {state} s WHERE s.[JobId] = j.[Id] AND s.[Name] = N'Processing' AND s.[CreatedAt] >= @start)");
            }

            if (criteria.HasEndFilter)
            {
                AddParameter(command, "@end", DbType.DateTime, criteria.EndTime);
                var terminal = $"FROM {state} s WHERE s.[JobId] = j.[Id] AND s.[Name] IN (N'Succeeded', N'Failed', N'Deleted')";
                where.Append($" AND ((EXISTS (SELECT 1 {terminal}) AND EXISTS (SELECT 1 {terminal} AND s.[CreatedAt] <= @end))"
                    + $" OR (NOT EXISTS (SELECT 1 {terminal}) AND EXISTS (SELECT 1 FROM {state} s WHERE s.[JobId] = j.[Id] AND s.[Name] = N'Processing' AND s.[CreatedAt] <= @end)))");
            }

            if (maxJobIdExclusive.HasValue)
            {
                AddParameter(command, "@beforeId", DbType.Int64, maxJobIdExclusive.Value);
                where.Append(" AND j.[Id] < @beforeId");
            }

            return where.ToString();
        }

        private static void AddParameter(DbCommand command, string name, DbType type, object value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.DbType = type;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        private static DbCommand CreateCommand(DbConnection connection, SqlServerAccess access)
        {
            var command = connection.CreateCommand();
            if (access.CommandTimeoutSeconds > 0)
                command.CommandTimeout = access.CommandTimeoutSeconds;
            return command;
        }

        /// <summary>True when the SQL Server fast path can be used for the current storage.</summary>
        private static bool IsSqlServerFastPathAvailable()
        {
            return GetSqlServerAccess() != null;
        }

        /// <summary>
        /// Job ids (newest first) matching the name / start / end filters, for searches that still need
        /// a per-job look at the console text.
        /// </summary>
        private static JobRef[] ListJobIdsFromSqlServer(SearchCriteria criteria)
        {
            var access = GetSqlServerAccess() ?? throw new InvalidOperationException("SQL Server fast path is not available.");
            var result = new List<JobRef>();
            using (var connection = access.OpenConnection())
            using (var command = CreateCommand(connection, access))
            {
                var where = BuildWhere(access, criteria, command, null);
                command.CommandText = $"SELECT j.[Id] FROM {Quote(access.Schema)}.{Quote("Job")} j WHERE {where} ORDER BY j.[Id] DESC";
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        result.Add(new JobRef(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture), null));
                    }
                }
            }
            return result.ToArray();
        }

        /// <summary>
        /// Computes one cache window entirely in SQL (searches without a console text filter). Results are
        /// ordered newest first and paged by job id: the window continues below the id of the previous window's
        /// overflow job, which is carried over as this window's first item.
        /// </summary>
        private static CachedWindow ComputeWindowFromSqlServer(SearchCriteria criteria, int windowStart, JobDto carriedOver)
        {
            var access = GetSqlServerAccess() ?? throw new InvalidOperationException("SQL Server fast path is not available.");
            var windowItems = new List<JobDto>();
            long? before = null;
            if (carriedOver != null)
            {
                windowItems.Add(carriedOver);
                before = long.Parse(carriedOver.JobRunId, CultureInfo.InvariantCulture);
            }

            // One row more than fits: it proves there are more results and becomes the next window's first item.
            var take = CacheWindowSize - windowItems.Count + 1;
            JobDto overflow = null;

            using (var connection = access.OpenConnection())
            using (var command = CreateCommand(connection, access))
            {
                var where = BuildWhere(access, criteria, command, before);
                var state = Quote(access.Schema) + "." + Quote("State");
                AddParameter(command, "@take", DbType.Int32, take);
                command.CommandText =
                    $"SELECT TOP (@take) j.[Id], j.[InvocationData], j.[Arguments], (SELECT MAX(s.[CreatedAt]) FROM {state} s WHERE s.[JobId] = j.[Id]) " +
                    $"FROM {Quote(access.Schema)}.{Quote("Job")} j WHERE {where} ORDER BY j.[Id] DESC";

                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var dto = new JobDto
                        {
                            JobRunId = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture),
                            Job = DeserializeJob(reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)),
                            EndTime = reader.IsDBNull(3) ? (DateTime?)null : DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)
                        };

                        if (windowItems.Count >= CacheWindowSize)
                            overflow = dto;
                        else
                            windowItems.Add(dto);
                    }
                }
            }

            return new CachedWindow(windowStart, windowItems, 0, overflow);
        }

        private static Job DeserializeJob(string invocationData, string arguments)
        {
            if (string.IsNullOrEmpty(invocationData))
                return null;

            try
            {
                var data = InvocationData.DeserializePayload(invocationData);
                if (!string.IsNullOrEmpty(arguments))
                    data.Arguments = arguments;
                return data.DeserializeJob();
            }
            catch
            {
                // Same as the storage's own job details: a job that can't be loaded has no Job.
                return null;
            }
        }
    }
}

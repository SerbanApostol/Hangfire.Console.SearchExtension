using Hangfire.Console.SearchExtension.Agents;
using Hangfire.Console.SearchExtension.Dashboard.Content.resx;
using Hangfire.Dashboard;
using Hangfire.Dashboard.Pages;
using Hangfire.Dashboard.Resources;
using System.Collections.Generic;
using System.Linq;

namespace Hangfire.Console.SearchExtension.Dashboard.Pages
{
    internal sealed class JobsSearchPage : RazorPage
    {
        public const string PageRoute = "/jobs/search";

        public override void Execute()
        {
            Layout = new LayoutPage(ConsoleSearchExtensionStrings.SearchPage_Title);

            int.TryParse(Query("from"), out int from);
            int.TryParse(Query("count"), out int perPage);
            string jobRunId = Query("jobId");
            string jobName = Query("jobName");
            string jobConsoleContent = Query("jobContent");
            string jobStartTime = Query("startTime");
            string jobEndTime = Query("endTime");

            // The search form sends no 'from', the pager links always do: no paging means a fresh search.
            bool isFreshSearch = string.IsNullOrEmpty(Query("from"));

            JobsSearchAgent.SearchWindow window;
            using (var connection = Storage.GetReadOnlyConnection())
            {
                window = JobsSearchAgent.GetFilteredJobs(jobRunId, jobName, jobConsoleContent, jobStartTime, jobEndTime, from, isFreshSearch);
            }
            // Only the cached window is known, not the real total. When more results exist, count one extra
            // so that the pager offers a next page; going there loads the next window.
            var pager = new Pager(from, perPage, DashboardOptions.DefaultRecordsPerPage, window.Start + window.Items.Count + (window.HasMore ? 1 : 0));

            var pageJobs = window.Items.Skip(System.Math.Max(0, pager.FromRecord - window.Start)).Take(pager.RecordsPerPage).ToList();
            if (pageJobs.Count < pager.RecordsPerPage && window.HasMore)
            {
                // The page straddles two cache windows (page size not dividing the window size)
                var nextWindow = JobsSearchAgent.GetFilteredJobs(jobRunId, jobName, jobConsoleContent, jobStartTime, jobEndTime, window.Start + JobsSearchAgent.CacheWindowSize, false);
                pageJobs.AddRange(nextWindow.Items.Take(pager.RecordsPerPage - pageJobs.Count));
            }

            WriteLiteral($@"<style>
    @media (prefers-color-scheme: dark) {{
        .form-control {{
            background-color: #22272e;
            color: #adbac7;
            border-color: #4d4d4d;
        }}
    }}
</style>

<div class=""row"">
    <div class=""col-md-3"">
        {Html.JobsSidebar()}
    </div>
    <div class=""col-md-9"">
        <h1 id=""page-title"" class=""page-header"">{ConsoleSearchExtensionStrings.SearchPage_Title}</h1>
        <div style=""margin-bottom: 20px;"">
            <form id=""searchForm"">
                <div class=""row"">
                    <div class=""form-group col-md-2"">
                        <label for=""jobId"">{ConsoleSearchExtensionStrings.Common_JobId}</label>
                        <input type=""text"" id=""jobId"" name=""jobId"" value=""{jobRunId}"" class=""form-control"">
                    </div>
                    <div class=""form-group col-md-4"">
                        <label for=""startTimeLocal""><u>{ConsoleSearchExtensionStrings.Common_From}</u></label>
                        <input type=""datetime-local"" id=""startTimeLocal"" placeholder=""{ConsoleSearchExtensionStrings.Common_Recommended}"" class=""form-control"" data-utc-target=""startTime"">
                        <input type=""hidden"" id=""startTime"" name=""startTime"" value=""{jobStartTime}"">
                    </div>
                    <div class=""form-group col-md-4"">
                        <label for=""endTimeLocal""><u>{ConsoleSearchExtensionStrings.Common_To}</u></label>
                        <input type=""datetime-local"" id=""endTimeLocal"" class=""form-control"" data-utc-target=""endTime"">
                        <input type=""hidden"" id=""endTime"" name=""endTime"" value=""{jobEndTime}"">
                    </div>
                    <div class=""form-group col-md-2"">
                        <button type=""submit"" form=""searchForm"" class=""btn btn-primary"" style=""margin-top: 25px;"">{ConsoleSearchExtensionStrings.Common_Search}</button>
                    </div>
                    <div class=""form-group col-md-6"">
                        <label for=""jobName""><u>{ConsoleSearchExtensionStrings.Common_JobName}</u></label>
                        <input type=""text"" id=""jobName"" name=""jobName"" value=""{jobName}"" placeholder=""{ConsoleSearchExtensionStrings.Common_Recommended}"" class=""form-control"">
                    </div>
                    <div class=""form-group col-md-6"">
                        <label for=""jobContent"">{ConsoleSearchExtensionStrings.Common_JobConsoleContent}</label>
                        <input type=""text"" id=""jobContent"" name=""jobContent"" value=""{jobConsoleContent}"" class=""form-control"">
                    </div>
                </div>
            </form>
            <script>
                // The visible date pickers hold LOCAL time and are never submitted.
                // The hidden fields (startTime / endTime) hold the same moment in UTC (ISO 8601), which is what the server compares against.
                document.querySelectorAll('input[data-utc-target]').forEach(function (picker) {{
                    var hidden = document.getElementById(picker.dataset.utcTarget);

                    // UTC (hidden) -> local (picker), e.g. when the page is reloaded with filters in the URL
                    if (hidden.value) {{
                        var date = new Date(hidden.value);
                        if (!isNaN(date)) {{
                            var localMillis = date.getTime() - date.getTimezoneOffset() * 60000;
                            picker.value = new Date(localMillis).toISOString().slice(0, 16);
                        }}
                    }}

                    // local (picker) -> UTC (hidden), whenever the user changes the picker
                    picker.addEventListener('change', function () {{
                        hidden.value = picker.value ? new Date(picker.value).toISOString() : '';
                    }});
                }});
            </script>
        </div>

        ");
            if (pager.TotalPageCount == 0)
            {
                WriteLiteral($@"<div class=""alert alert-info"">
            {ConsoleSearchExtensionStrings.SearchJobsPage_NoJobs}
        </div>");
            }
            else
            {
                WriteLiteral($@"<div class=""js-jobs-list"">
            <div class=""btn-toolbar btn-toolbar-top"">
                {Html.PerPageSelector(pager)}
            </div>

            <div class=""table-responsive"">
                <table class=""table"" aria-describedby=""page-title"">
                    <thead>
                        <tr>
                            <th class=""min-width"">{Strings.Common_Id}</th>
                            <th>{Strings.Common_Job}</th>
                            <th>{ConsoleSearchExtensionStrings.SearchJobsPage_Table_JobContentLine}</th>
                            <th class=""align-right"">{ConsoleSearchExtensionStrings.SearchJobsPage_Table_Ended}</th>
                        </tr>
                    </thead>
                    <tbody>
                    ");
                foreach (var job in pageJobs)
                {
                    WriteLiteral($@"   <tr class=""js-jobs-list-row hover"">
                                <td class=""min-width"">
                                    {Html.JobIdLink(job.JobRunId)}
                                </td>
                                <td class=""word-break"">
                                    {Html.JobNameLink(job.JobRunId, job.Job)}
                                </td>
                                <td class=""word-break"">
                                    {Html.Raw(Html.HtmlEncode(job.ConsoleLineForContext))}
                                </td>
                                <td class=""min-width align-right"">
                                    ");
                    if (job.EndTime.HasValue)
                    {
                        WriteLiteral($@"{Html.LocalTime(job.EndTime.Value)}");
                    }
                    WriteLiteral($@"</td>
                            </tr>
                        ");
                }
                WriteLiteral($@"</tbody>
                </table>
            </div>

            {Html.Paginator(pager)}
        </div>
        <script>
            // Hangfire's Pager/PerPageSelector only emit '?from=..&count=..' links, which would drop the search filters.
            // Merge the currently applied filters (from the page URL) into those links; the server finds the cached results by them.
            (function () {{
                var current = new URLSearchParams(window.location.search);
                document.querySelectorAll('.js-jobs-list a[href*=""from=""]').forEach(function (a) {{
                    var url = new URL(a.getAttribute('href'), window.location.href);
                    current.forEach(function (value, key) {{
                        if (key !== 'from' && key !== 'count') url.searchParams.set(key, value);
                    }});
                    a.setAttribute('href', url.pathname + url.search);
                }});
            }})();
        </script>");
            }
            WriteLiteral($@"
    </div>
</div>
");
        }
    }
}

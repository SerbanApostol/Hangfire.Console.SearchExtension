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

            List<JobsSearchAgent.JobDto> jobsList;
            using (var connection = Storage.GetReadOnlyConnection())
            {
                jobsList = JobsSearchAgent.GetFilteredJobs(jobRunId, jobName, jobConsoleContent, jobStartTime, jobEndTime);
            }
            var pager = new Pager(from, perPage, DashboardOptions.DefaultRecordsPerPage, jobsList.Count);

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
                        <label for=""startTime"">{ConsoleSearchExtensionStrings.Common_From}</label>
                        <input type=""datetime-local"" id=""startTime"" name=""startTime"" value=""{jobStartTime}"" class=""form-control"">
                    </div>
                    <div class=""form-group col-md-4"">
                        <label for=""endTime"">{ConsoleSearchExtensionStrings.Common_To}</label>
                        <input type=""datetime-local"" id=""endTime"" name=""endTime"" value=""{jobEndTime}"" class=""form-control"">
                    </div>
                    <div class=""form-group col-md-2"">
                        <button type=""submit"" form=""searchForm"" class=""btn btn-primary"" style=""margin-top: 25px;"">{ConsoleSearchExtensionStrings.Common_Search}</button>
                    </div>
                    <div class=""form-group col-md-6"">
                        <label for=""jobName"">{ConsoleSearchExtensionStrings.Common_JobName}</label>
                        <input type=""text"" id=""jobName"" name=""jobName""  value=""{jobName}""class=""form-control"">
                    </div>
                    <div class=""form-group col-md-6"">
                        <label for=""jobContent"">{ConsoleSearchExtensionStrings.Common_JobConsoleContent}</label>
                        <input type=""text"" id=""jobContent"" name=""jobContent"" value=""{jobConsoleContent}"" class=""form-control"">
                    </div>
                </div>
            </form>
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
                foreach (var job in jobsList.Skip(pager.FromRecord).Take(pager.RecordsPerPage))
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
        </div>");
            }
            WriteLiteral($@"
    </div>
</div>
");
        }
    }
}

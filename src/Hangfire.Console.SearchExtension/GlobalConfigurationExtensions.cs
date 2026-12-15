using Hangfire.Console.SearchExtension.Dashboard.Content.resx;
using Hangfire.Console.SearchExtension.Dashboard.Pages;
using Hangfire.Dashboard;
using System;

namespace Hangfire.Console.SearchExtension
{
    /// <summary>
    /// Provides extension methods to setup Hangfire.Console.
    /// </summary>
    public static class GlobalConfigurationExtensions
    {
        /// <summary>
        /// Configures Hangfire to use Console.
        /// </summary>
        /// <param name="configuration">Global configuration</param>
        public static IGlobalConfiguration UseHangfireJobSearch(this IGlobalConfiguration configuration)
        {
            return configuration.UseHangfireJobSearch(true);
        }

        /// <summary>
        /// Configures Hangfire to use Console.
        /// </summary>
        /// <param name="configuration">Global configuration</param>
        /// <param name="useSqlServerFastPath">
        /// When true (default) and Hangfire uses SQL Server storage, searches filter jobs with set-based queries
        /// against Hangfire's tables instead of loading every job through the storage API. This relies on
        /// Hangfire.SqlServer's table layout; if the storage is not SQL Server, or a query fails, the
        /// storage-agnostic search is used automatically. Pass false to always use the storage API.
        /// </param>
        public static IGlobalConfiguration UseHangfireJobSearch(this IGlobalConfiguration configuration, bool useSqlServerFastPath = true)
        {
            if (configuration == null)
                throw new ArgumentNullException(nameof(configuration));

            Agents.JobsSearchAgent.UseSqlServerFastPath = useSqlServerFastPath;

            DashboardRoutes.Routes.AddRazorPage(JobsSearchPage.PageRoute, x => new JobsSearchPage());
            JobsSidebarMenu.Items.Add(page => new MenuItem(ConsoleSearchExtensionStrings.SearchPage_Title, page.Url.To(JobsSearchPage.PageRoute))
            {
                Active = page.RequestPath.StartsWith(JobsSearchPage.PageRoute),
                //Metric = TagDashboardMetrics.JobsStoppedCount,
            });

            return configuration;
        }
    }
}

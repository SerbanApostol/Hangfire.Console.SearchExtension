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
        /// <param name="options">Options for console</param>
        public static IGlobalConfiguration UseHangfireJobSearch(this IGlobalConfiguration configuration)
        {
            if (configuration == null)
                throw new ArgumentNullException(nameof(configuration));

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

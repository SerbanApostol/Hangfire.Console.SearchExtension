# Hangfire.Console.SearchExtension
[<img src="https://www.nuget.org/favicon.ico" alt="NuGet" height="20"/>RBC.Hangfire.Console.SearchExtension](https://www.nuget.org/packages/RBC.Hangfire.Console.SearchExtension/)

![screenshot](https://raw.githubusercontent.com/SerbanApostol/Hangfire.Console.SearchExtension/master/Content/search_page_screenshot.png)

A simple page to search Hangfire jobs. Finds jobs that have run or are running by date constraints, name of the recurring job, error on failed state, or the content of the console that is output using the extension [Hangfire.Console](https://github.com/pieceofsummer/Hangfire.Console) (this project is independent but has support for Hangfire.Console and was inspired by it).

Due to the way it searches, new searches with content lookup are rather slow for more than about 10,000 not expired run jobs. As a result, caching is used and the cache expires 10 minutes after the search is abandoned. To force a reload, press the search button. It is worth mentioning in case data becomes stale fast for you.

It is storage agnostic but has a faster path for SQL Server if no error is encountered.

## Instructions
Install a package from Nuget. 
```
Install-Package RBC.Hangfire.Console.SearchExtension
```

Then add this in your code:

## For DotNetCore  :
for service side:
```csharp
services.AddHangfire(config => config.UseSqlServerStorage(Configuration.GetConnectionString("HangfireConnection"))
                                                 .UseHangfireJobSearch())
```
or
```csharp
services.AddHangfire(config => config.UseSqlServerStorage(Configuration.GetConnectionString("HangfireConnection"))
                                                 .UseHangfireJobSearch(useSqlServerFastPath: true))
```

## For NetFramework  :
for startup side:
```csharp
GlobalConfiguration.Configuration.UseSqlServerStorage("HangfireConnection").UseHangfireJobSearch()
```
or
```csharp
GlobalConfiguration.Configuration.UseSqlServerStorage("HangfireConnection").UseHangfireJobSearch(useSqlServerFastPath: true)
```

## License
Authored by: Serban Apostol (SerbanApostol)

This project is under MIT license. You can obtain the license copy [here](https://github.com/SerbanApostol/Hangfire.Console.SearchExtension/blob/master/LICENSE).

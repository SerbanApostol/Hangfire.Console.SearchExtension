# Hangfire.Console.SearchExtension
[<img src="https://www.nuget.org/favicon.ico" alt="NuGet" height="20"/>RBC.Hangfire.Console.SearchExtension](https://www.nuget.org/packages/RBC.Hangfire.Console.SearchExtension/)

![screenshot](https://raw.githubusercontent.com/SerbanApostol/Hangfire.Console.SearchExtension/master/Content/search_page_screenshot.png)

A simple page to serarch Hangfire jobs. Finds jobs that have run or are running by date constraints, name of the recurring job, error on failed state, or the content of the console that is output using the extension [Hangfire.Console](https://github.com/pieceofsummer/Hangfire.Console) (this project is independent but has support for Hangfire.Console and was inspired by it).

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

## For NetFramework  :
for startup side:
```csharp
GlobalConfiguration.Configuration.UseSqlServerStorage("HangfireConnection").UseHangfireJobSearch()
```

## License
Authored by: Serban Apostol (SerbanApostol)

This project is under MIT license. You can obtain the license copy [here](https://github.com/SerbanApostol/Hangfire.Console.SearchExtension/blob/master/LICENSE).

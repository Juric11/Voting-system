# STI Election Code Guide

This guide maps the seven EDP topics to the current web application and shared data-access code.

## Project overview

- The ASP.NET Core web application starts in [StiElection.Web/Program.cs](StiElection.Web/Program.cs).
- Election models and application logic are in [StiElection.Web/Models.cs](StiElection.Web/Models.cs).
- SQL Server data access is implemented in [SqlElectionRepository.cs](SqlElectionRepository.cs), which the web project includes as shared source.
- Database connection setup is in [DatabaseConnection.cs](DatabaseConnection.cs); tables and stored procedures are defined in [Database/Schema.sql](Database/Schema.sql).

## EDP 1 - Delegates and Events

The web app passes endpoint handler delegates to ASP.NET Core routing methods such as `MapGet` and `MapPost` in `StiElection.Web/Program.cs`. The current application does not define a custom event-logging system.

## EDP 2 - Collections and Generics

Election data uses generic collections, including `List<Candidate>`, `List<Voter>`, and `List<Position>` in `StiElection.Web/Models.cs`. Ballot choices use dictionaries, and sets are used for membership and duplicate checks in the shared data-access code.

## EDP 3 - Exception Handling

The web startup and request handlers catch failures and report useful messages in `StiElection.Web/Program.cs`. Database transactions in `SqlElectionRepository.cs` roll back and rethrow errors so callers can handle them.

## EDP 4 - Threads

The shared SQL repository uses `Parallel.ForEach` to process voter records. The code does not directly create `Thread` objects.

## EDP 5 - Streams and Handling Files

The repository reads data through `FileStream`, while `StiElection.Web/Program.cs` saves candidate photos from uploaded files. `DatabaseConnection.cs` also reads JSON configuration through a stream.

## EDP 6 - .NET Assemblies

The web project targets .NET 8 and references `Microsoft.Data.SqlClient` in `StiElection.Web/StiElection.Web.csproj`. The source does not appear to use reflection APIs to load or inspect assemblies at runtime.

## EDP 7 - Database Programming

`SqlElectionRepository.cs` performs election, voter, candidate, and ballot operations using SQL Server connections, commands, stored procedures, and transactions. The database structure and procedures are defined in `Database/Schema.sql`.

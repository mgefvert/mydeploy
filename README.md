# mydeploy

mydeploy exports MySQL schema objects to source-controlled SQL files. MySQL 8.0 is the recommended baseline.
MySQL 8.4, 9.7, and later releases are optional targets.

## Preview a deployment

```sh
dotnet run --project mydeploy -- schema deploy --project ./schema --login-path dev --database example --dry-run
```

The project may contain flat, grouped, or nested SQL files, with multiple objects per file. The planner reads 
object names and types from SQL. Use `CREATE` declarations, `CREATE INDEX`, and `ALTER TABLE … ADD` against 
declared tables. Use `DELIMITER` for stored programs with compound bodies. Empty projects, duplicate 
declarations, and unsupported statements produce diagnostics.

The preview writes migration SQL to standard output and sends its summary and risk diagnostics to standard 
error. Use `-q` or `--quiet` to suppress SQL. Destructive plans return exit code `2` unless `--violent` is 
provided. Every preview is read-only, including with `--violent`.

The planner handles common table definitions and compares stored-program text and creation settings. 
Semantically equivalent complex queries can still appear as replacements. Server-side validation of changes 
against existing data belongs to the execution phase.

## Local testing

Use the .NET 10 SDK, a local MySQL server, and the MySQL command-line client. The integration test expects 
a `root.local` login path with permission to create and drop scratch databases and create the objects in the 
test fixture.

If the login path needs to be configured, run this command and enter the password when prompted.

```sh
mysql_config_editor set --login-path=root.local --host=localhost --user=root --password
```

Run `dotnet test` from the repository root. The integration test uses `mysql` on your `PATH`, or the full 
executable path in `MYSQL_CLIENT` if set. It creates and removes uniquely named `mydeploy_test_*` databases 
and writes its exports to a temporary directory.

To run the database-free tests alone, use `dotnet test --filter "TestCategory!=MySql"`.

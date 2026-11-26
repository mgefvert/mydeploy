# mydeploy

mydeploy exports MySQL schema objects to source-controlled SQL files. MySQL 8.0 is the recommended baseline.
MySQL 8.4, 9.7, and later releases are optional targets.

## Deploy a schema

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

Omit `--dry-run` to apply the plan. The command prints each migration statement before it runs unless
`--quiet` is set. If any step requires `--violent`, the entire plan is held until you supply the flag.
Deploy checks whether potentially destructive table changes would affect existing rows. An empty table can
be altered or dropped without `--violent`. Deploy uses a MySQL write lock and checks the table again before
that step, so the account needs `SELECT` and `LOCK TABLES` privileges to use this path. A dry run only reports
what it sees at the time of the preview. Removing a live view, routine, or trigger still requires `--violent`.
Before applying changes, deploy checks existing data for common constraint violations and rechecks the
live schema. MySQL validates each statement as it runs.

MySQL commits many DDL statements individually. If a deployment stops midway, the command reports how
many statements completed. The next run builds its plan from the live schema. A successful run verifies
that the target matches the project. The planner compares stored-program text and creation settings,
so semantically equivalent complex queries can still appear as replacements.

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

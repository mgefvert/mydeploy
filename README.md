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

By default, deploy keeps server tables, views, routines, and triggers that have no declaration in the project.
Use `--remove-missing-objects` to remove those objects and make the schema match the project. Dropping a
populated table still requires `--violent`. Columns, indexes, and constraints inside a declared table are
reconciled in either mode. A declared foreign key can reference a retained server table.

Deploy requires `--violent` for changes that can lose or convert existing values on populated tables. Changes
to keys, indexes, constraints, column comments and defaults, and lossless type widening can run without it.
Making a column `NOT NULL` or adding it to a primary key requires all existing values in that column to be
non-null, even if a default is declared.

Deploy checks existing rows for common constraint violations before applying changes. In cases that rely on
table emptiness or the absence of `NULL` values, it takes a MySQL write lock and checks again before altering the
table. These checks require `SELECT` and `LOCK TABLES` privileges. Resolve incompatible data separately, then
retry the deployment. MySQL validates each statement as it runs.

MySQL commits many DDL statements individually. If a deployment stops midway, the command reports how
many statements completed. The next run builds its plan from the live schema. A successful run verifies
that the declared objects match the project. The planner compares stored-program text and creation settings,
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

### Docker database matrix

From PowerShell, run the same suite against MySQL 8.0, 8.4, 9.7, and `latest`, and MariaDB 10.11, 11.4, and 11.8.

```powershell
./scripts/test-database-matrix.ps1
./scripts/test-database-matrix.ps1 -Images 'mysql:8.0', 'mariadb:11.8'
./scripts/test-database-matrix.ps1 -Images 'mysql:8.0' -ServerArguments '--collation-server=utf8mb4_unicode_ci'
```

On Windows, you can launch the runner with a process-only execution policy if script execution is restricted.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ./scripts/test-database-matrix.ps1
```

The runner uses a Linux container on a random loopback port for each image. It reports the server version and result,
removes the container and its anonymous data volume, and exits nonzero if any target fails. Docker runs the SQL client
inside each container. The matrix uses disposable credentials and leaves the local `root.local` setup in place.
The servers use their image defaults, and MariaDB runs serve as compatibility checks. Use `--port` when
connecting mydeploy to a server on a nondefault TCP port.

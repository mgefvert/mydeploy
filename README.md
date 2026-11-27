# mydeploy

mydeploy is a schema deployment tool for MySQL and MariaDB. Export a database into readable SQL files,
keep those files in Git, and deploy changes to another database. The tool compares the project with the
target schema and plans the DDL needed to bring the declared objects into sync.

It handles tables, indexes, primary and foreign keys, check constraints, views, stored procedures,
stored functions, and triggers. The project contains schema definitions. Row data, data backfills, grants,
and scheduled events are outside its scope.

## Getting started

Packages from [GitHub Releases](https://github.com/mgefvert/mydeploy/releases) are portable ZIP files
that require the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0). Extract the ZIP,
open a terminal in the extracted directory, and run:

```sh
dotnet mydeploy.dll help
```

To build from source, initialize the DotNetCommons submodule and use the .NET 10 SDK:

```sh
git clone --recurse-submodules https://github.com/mgefvert/mydeploy.git
cd mydeploy
dotnet build -c Release
dotnet run --project mydeploy -- help
```

For the examples below, set up a login path named `dev` with MySQL's `mysql_config_editor`. The command
prompts for the password.

```sh
mysql_config_editor set --login-path=dev --host=localhost --user=mydeploy_user --password
```

## Commands

### `schema generate`

Export an existing schema to a project directory.

```sh
dotnet mydeploy.dll schema generate --project ./schema --database app_dev --login-path dev --group-objects
```

The default layout uses type-prefixed filenames such as `table.orders.sql` and `view.open_orders.sql`.
With `--group-objects` (`-g`), the export uses directories such as `tables/orders.sql`,
`views/open_orders.sql`, `procedures/`, `functions/`, and `triggers/`. Indexes and table constraints go
in the table's file.

Generation overwrites changed files at their expected paths, skips identical files, and reports other
SQL files for review. Use Git to review the changes, especially when an object was removed or renamed.
An export keeps a column's `AUTO_INCREMENT` attribute and omits the live table counter, so inserts
alone do not change the schema files.

### `schema deploy`

Preview the changes the project would make to an existing target database:

```sh
dotnet mydeploy.dll schema deploy --project ./schema --database app_staging --login-path dev --dry-run
```

Apply the plan by omitting `--dry-run`:

```sh
dotnet mydeploy.dll schema deploy --project ./schema --database app_staging --login-path dev
```

Deploy reads `.sql` files recursively. Flat files, grouped files, and files with multiple declarations
can be mixed. Deploy identifies objects by their SQL declarations. Use `CREATE` definitions,
`CREATE INDEX`, or `ALTER TABLE … ADD` against a declared table. Use `DELIMITER` for compound stored
procedure, function, and trigger bodies. Malformed or duplicate declarations produce diagnostics with
their file and line.

| Option | Behavior |
| --- | --- |
| `--dry-run` | Print the plan to standard output and send summaries and risk messages to standard error. The preview is read-only. |
| `--quiet`, `-q` | Suppress migration SQL. Summaries and errors remain visible. |
| `--remove-missing-objects` | Remove server tables, views, routines, and triggers absent from the project. By default, those objects are kept. Columns, indexes, and constraints within a declared table are reconciled in either mode. |
| `--violent` | Allow plans that can discard or convert existing values, such as dropping a populated table or narrowing a populated column. Without this option, a destructive plan exits with code `2` before applying any step. |

Without `--quiet`, deploy prints each migration statement before it runs. It checks for common data
conflicts such as duplicates, orphaned foreign keys, and `NULL` values in a proposed `NOT NULL` column
or primary key. Resolve incompatible rows separately and retry. A default does not backfill existing
`NULL` values. When deploy relies on table emptiness or the absence of `NULL` values for safety,
it takes a write lock and checks again before the change.

### Connection options

Both commands take an existing database and a local project directory.

| Option | Meaning |
| --- | --- |
| `--project`, `-p` | Project directory to read or write. |
| `--database`, `-d` | Source database for generate or target database for deploy. |
| `--login-path`, `-c` | Named entry in `.mylogin.cnf`. The default location is `%APPDATA%\MySQL\.mylogin.cnf` on Windows and `~/.mylogin.cnf` on Linux. |
| `--server`, `-s` | Server hostname or IP address. Defaults to the login path's host or `localhost`. |
| `--port` | TCP port. Defaults to `3306`. |
| `--user`, `-u` | MySQL user. Required when a login path does not supply one. |
| `--password` | MySQL password. Prefer a login path so passwords stay out of shell history and command arguments. |

Explicit server, user, and password settings override the corresponding login-path values. For command
help, run `dotnet mydeploy.dll help schema generate` or `dotnet mydeploy.dll help schema deploy`.

## Compatibility and operational notes

- **Database versions.** MySQL 8.0 is the recommended baseline. The integration matrix has passed on
  MySQL 8.0.46, 8.4.13, 9.7.4, and 26.10.0, and on MariaDB 10.11.19, 11.4.13, and 11.8.9. It also
  passed on MySQL 8.0 with `utf8mb4_unicode_ci` as the server default. These checks cover the repository's
  fixtures. Review engine-specific SQL and collation names before deploying across database families.
- **Operating systems.** The full integration matrix passed with the CLI on Windows and the database
  servers in Linux containers. A Linux x64 smoke test with MySQL 8.0 passed schema export, dry-run,
  deployment, and a second dry-run that found no changes. The Linux test used direct connection
  options. The full Linux matrix and Linux login-path lookup still need verification.
- **Schema visibility.** Run with an account that can see every object the project manages. View,
  trigger, and routine definitions require the appropriate privileges. Deploy also needs DDL
  permissions and may need `SELECT` and `LOCK TABLES` for data checks. The matrix uses disposable
  administrative accounts. Test the privileges of your application’s deployment account separately.
- **Deployment recovery.** MySQL and MariaDB can commit DDL statement by statement. A failure can
  leave part of a plan applied. Deploy reports how many steps completed, and a retry builds a new
  plan from the actual schema. Take backups and use a staging rehearsal before changing production.
  A foreign key may be temporarily removed and rebuilt when its participating columns or supporting
  indexes change. Plan a maintenance window for changes that can interrupt live traffic.
- **SQL comparison.** The planner compares declarations and server metadata. Semantically equivalent
  complex views and stored programs can still appear as replacements. Check the preview, particularly
  for generated expressions, vendor-specific features, and dependencies outside the target schema.

## Testing

Run `dotnet test` with the .NET 10 SDK. The integration tests use the `root.local` login path and
require permission to create and drop temporary test databases. The SQL client is `mysql` on your
`PATH`, or the executable named by `MYSQL_CLIENT`. To run the database-free tests alone:

```sh
dotnet test --filter "TestCategory!=MySql"
```

With Docker running in Linux container mode, use PowerShell to run the database matrix. It starts a
disposable server on a random loopback port for each image, runs the suite, and cleans up afterward.

```powershell
./scripts/test-database-matrix.ps1
./scripts/test-database-matrix.ps1 -Images 'mysql:8.0' -ServerArguments '--collation-server=utf8mb4_unicode_ci'
```

## Releases

Build the portable ZIP and its SHA-256 checksum locally. The files go under `mydeploy/obj/release/<tag>/`.

```powershell
./scripts/new-github-release.ps1 -Tag v0.1.0
```

To create a GitHub release draft, install the [GitHub CLI](https://cli.github.com/) and sign in with
`gh auth login`. Commit the release changes, create and push the tag, and run the script from a clean
checkout of that tagged commit.

```powershell
git tag -a v0.1.0 -m "mydeploy v0.1.0"
git push origin v0.1.0
./scripts/new-github-release.ps1 -Tag v0.1.0 -CreateDraft
```

The draft includes generated notes, the ZIP, and its checksum. Review it on GitHub before publishing.
Use `-Repository owner/repo` to select a different repository.

## Bugs and contributions

[Open an issue](https://github.com/mgefvert/mydeploy/issues/new) for a bug or feature request. For bugs,
include your OS, mydeploy version or commit, database version, the command you ran, and the expected
and actual results. A small SQL fixture and the relevant dry-run output help reproduce planner issues.
Remove credentials and private data from anything you post.

[Pull requests](https://github.com/mgefvert/mydeploy/pulls) are welcome. Include a focused regression
test for behavior changes and note which database versions you tested.

## License

[GNU General Public License, version 3](LICENSE).

# mydeploy

mydeploy is a schema deployment tool for MySQL and MariaDB. Export a database into readable SQL files,
keep those files in Git, and deploy changes to another database. The tool compares the project with the
target schema and plans the DDL needed to bring the declared objects into sync.

It handles tables, indexes, primary and foreign keys, check constraints, views, stored procedures,
stored functions, and triggers. The project contains schema definitions, plus optional `predeploy.sql` and
`postdeploy.sql` scripts for data changes that a schema comparison cannot express. Grants and scheduled
events are outside its scope.

The `shadow` commands copy a production database to a local development database and deploy your
branch's schema to it, so you can work against real data without writing migrations.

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
| `--force-scripts` | Run `predeploy.sql` and `postdeploy.sql` even when the plan has no schema changes. |

Without `--quiet`, deploy prints each migration statement before it runs. It checks for common data
conflicts such as duplicates, orphaned foreign keys, and `NULL` values in a proposed `NOT NULL` column
or primary key. Resolve incompatible rows separately and retry. A default does not backfill existing
`NULL` values. When deploy relies on table emptiness or the absence of `NULL` values for safety,
it takes a write lock and checks again before the change.

#### `predeploy.sql` and `postdeploy.sql`

Some schema changes need data work that a comparison cannot infer. A renamed column looks like a dropped
column and a new one. A split column needs its values moved. Put that SQL in two optional files at the
root of the project directory:

| File | Runs | Typical use |
| --- | --- | --- |
| `predeploy.sql` | Before the schema changes | Rename columns or tables so the planner sees no difference, or reshape data that a schema change would reject. |
| `postdeploy.sql` | After the schema changes are applied and verified | Populate new columns and backfill data. |

These are schema change scripts. They run wherever the schema is deployed, including production. They are
not for infrastructure or environment fixes.

Deploy runs them only when the project differs from the target schema. With no schema changes, deploy
prints `No schema changes. Skipping predeploy.sql and postdeploy.sql.` and exits. Use `--force-scripts`
to run them anyway. The sequence is:

1. Take the deployment lock and plan against the live schema. Stop here if there are no changes.
2. Run `predeploy.sql`, then plan again, because the script may have changed the schema.
3. Check the new plan for destructive steps, apply it, and verify the result.
4. Run `postdeploy.sql`.

mydeploy does not record which scripts have run. Write each script so that running it twice is harmless,
or empty it after each release. A script left over from the last release runs again with the next schema
change. Each script runs statement by statement on its own session, so `SET` statements and user
variables do not affect the deploy session. `DELIMITER` works as it does in schema files.

`--dry-run` cannot simulate the scripts. It plans against the current schema, reports that the scripts
would run, and runs neither. A rename in `predeploy.sql` can therefore show up in the preview as a
destructive drop. If a plan needs `--violent` after `predeploy.sql` has run, deploy exits with code `2`
and reports that `predeploy.sql` ran and `postdeploy.sql` did not.

### Connection options

Both commands take an existing database and a local project directory.

| Option | Meaning |
| --- | --- |
| `--project`, `-p` | Project directory to read or write. |
| `--database`, `-d` | Source database for generate or target database for deploy. |
| `--login-path`, `-c` | Named entry in `.mylogin.cnf`. The default location is `%APPDATA%\MySQL\.mylogin.cnf` on Windows and `~/.mylogin.cnf` on Linux. |
| `--server`, `-s` | Server hostname or IP address. Defaults to the login path's host or `localhost`. |
| `--port` | TCP port. Defaults to the login path's port or `3306`. |
| `--user`, `-u` | MySQL user. Required when a login path does not supply one. |
| `--password` | MySQL password. Prefer a login path so passwords stay out of shell history and command arguments. |

Explicit server, port, user, and password settings override the corresponding login-path values. For command
help, run `dotnet mydeploy.dll help schema generate` or `dotnet mydeploy.dll help schema deploy`.

## Shadow databases: a local copy of production

The `shadow` commands keep a local development database in step with production plus your branch's
changes. Pull a dump of production, reload the local database from it, and deploy the project to it:

```sh
dotnet mydeploy.dll shadow refresh
```

| Command | Does |
| --- | --- |
| `shadow pull` | Dump the remote database to the local dump file with `mysqldump`. |
| `shadow reload` | Drop and recreate the local database, then load the dump file with `mysql`. |
| `shadow transform` | Deploy the project to the local database, then run `shadow.sql`. |
| `shadow refresh` | `pull`, `reload`, and `transform` in order, stopping at the first failure. |

The shadow commands and the `schema` commands are separate. Shadow commands take their connections only
from `mydeploy.json` and accept no connection options. The `schema` commands never read `mydeploy.json`.

### `mydeploy.json`

Shadow commands read `mydeploy.json` from the current directory, or the file named by `--config`. Paths
in it are relative to the file. It names exactly two endpoints. Data always flows from
`remoteConnection` to `localConnection`, never the other way.

```jsonc
{
  "project": "schema",
  "remoteConnection": { "loginPath": "app.prod", "database": "app" },
  "localConnection":  { "loginPath": "root.local", "database": "app_dev" },
  "shadow": {
    "tables": {
      "log":     { "where": "time >= CURDATE() - INTERVAL 1 MONTH" },
      "reports": { "data": false }
    }
  }
}
```

| Key | Meaning |
| --- | --- |
| `project` | Schema project directory. Required. `mydeploy.json` must be outside it. |
| `remoteConnection.loginPath`, `.database` | Production login path and database. Only `mysqldump` and read-only queries use it. |
| `localConnection.loginPath`, `.database` | Local login path and database that `reload` drops and recreates. |
| `localConnection.collation` | Collation for the recreated database. Defaults to the remote database's collation. Set it when the local server is a different family, for example MariaDB locally and MySQL in production. |
| `localConnection.allowNonLoopback` | Allow a local login path whose host is not this machine, such as a shared development server. Defaults to `false`. |
| `shadow.dumpFile` | Dump file location. Defaults to `mydeploy/<login path>.<database>.sql.gz` under the local application data directory (`%LOCALAPPDATA%` on Windows, `~/.local/share` on Linux). |
| `shadow.tables.<name>.where` | Dump only the rows of this table that match the condition. |
| `shadow.tables.<name>.data` | `false` dumps the table's structure without rows. |
| `shadow.dumpArguments` | Extra `mysqldump` options, for example `["--max-allowed-packet=256M"]`. |

Connections use login paths only. A key containing `password` anywhere in the file is an error. Keep
credentials in `.mylogin.cnf` with `mysql_config_editor`. Unknown keys are errors, so a typo cannot
silently change what a command touches.

### Safety checks

The shadow commands exist to make it very hard to drop a production database by accident:

- `remoteConnection` is never written to. Shadow commands use it only with `mysqldump` and with
  `information_schema` queries.
- Before writing, `reload` and `transform` read the local server's identity: `@@server_uuid` on MySQL,
  or host name, port, and data directory on MariaDB. They compare it with the identity recorded when
  the dump was pulled. A local login path that reaches the production server, for example through an
  SSH tunnel on a local port, is refused if it names the remote database. If it reaches the same server
  under a different database name, the commands warn.
- The local login path's host must be `localhost` or a loopback address unless
  `localConnection.allowNonLoopback` is `true`.
- `transform` checks that mydeploy's own connection reaches the same server as the `mysql` client.
  mydeploy reads host, port, user, and password from a login path. If a login path also sets something
  mydeploy does not read, such as a socket, and the two connections reach different servers, transform
  refuses rather than deploying to the wrong one.
- `reload` and `refresh` show the server and database and ask before dropping it. `refresh` asks before
  the dump starts. Use `--yes` (`-y`) in scripts. Without a terminal and without `--yes`, they stop.

### `shadow pull`

Pull runs `mysqldump` with `--single-transaction`, `--hex-blob`, and `--no-tablespaces`, and writes a
compressed dump plus a small `.json` file that records where and when it came from. It dumps structure,
routines, and triggers first, then rows, then each filtered table. Each pass is a separate transaction,
so the filtered tables are not from exactly the same moment as the rest. The previous dump is replaced
only when every pass succeeds. Scheduled events are not dumped.

There is one dump file per project, not a history: shadow always works from the latest production copy.
The dump contains production data. Keep it out of the repository. Pull warns when the dump file is inside
a Git working tree.

### `shadow reload`

Reload drops and recreates the local database, then streams the dump into `mysql --binary-mode`. It
removes `DEFINER` clauses, because production accounts rarely exist locally, and the obsolete
`NO_AUTO_CREATE_USER` SQL mode from MySQL 5.7 dumps. Row data passes through unchanged. Run reload again
to start over from the same dump without downloading it again.

### `shadow transform` and `shadow.sql`

Transform deploys the project to the local database the way `schema deploy` would, including
`predeploy.sql` and `postdeploy.sql`. It accepts the same `--dry-run`, `--quiet`, `--remove-missing-objects`,
`--violent`, and `--force-scripts` options with the same defaults. A plan that would need `--violent` in
production also needs it locally. You find out before the release.

After a successful deploy, transform runs `shadow.sql` from the directory of `mydeploy.json`. That file
is for making the local copy comfortable to debug, never for schema changes:

```sql
-- shadow.sql
UPDATE users SET password_hash = '<hash of "test">';
UPDATE users SET mfa_secret = NULL;
INSERT IGNORE INTO users (id, email) VALUES (999999, 'developer@example.test');
```

`shadow.sql` runs on every transform, including when there are no schema changes, so write it so that
it can run twice. It does not run when the deploy fails or is blocked. It is optional.

### Client programs

Shadow commands run `mysql` and `mysqldump` from `PATH`, or `mariadb` and `mariadb-dump` when the MySQL
programs are missing. Set `MYDEPLOY_MYSQL` and `MYDEPLOY_MYSQLDUMP` to use other programs. MySQL clients
read login paths natively. MariaDB clients cannot read `.mylogin.cnf`, so mydeploy decodes the login path
and passes it through a temporary option file that it deletes afterward. Use a client from the same
family as the remote server when you can. MySQL's `mysqldump` against MariaDB, or the reverse, is the
most common source of dump errors.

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
`PATH`, or the executable named by `MYSQL_CLIENT`. The shadow tests also need `mysqldump` on `PATH` and use
`root.local` for both endpoints. The database matrix skips them. To run the database-free tests alone:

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

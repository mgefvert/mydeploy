# mydeploy

mydeploy exports MySQL schema objects to source-controlled SQL files. MySQL 8.0 is the recommended baseline.
MySQL 8.4, 9.7, and later releases are optional targets.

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

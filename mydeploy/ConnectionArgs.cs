using System.ComponentModel.DataAnnotations;
using DotNetCommons.Commands;

namespace mydeploy;

public class ConnectionArgs
{
    [Required, CommandLineOption('p', "project", "Project directory for the schema's .sql files.")]
    public string Project { get; set; } = null!;
        
    [CommandLineOption('c', "login-path", "Connection - mysql_config_editor login-path to use.")]
    public string? Connection { get; set; }

    [CommandLineOption('u', "user", "MySQL user name.")]
    public string? User { get; set; }

    [CommandLineOption('d', "database", "MySQL database name.")]
    public string? Database { get; set; }
    
    [CommandLineOption('s', "server", "MySQL remote server name.")]
    public string? Server { get; set; }

    [CommandLineOption("port", "MySQL TCP port. Defaults to 3306.")]
    public int? Port { get; set; }
    
    [CommandLineOption("password", "MySQL password.")]
    public string? Password { get; set; }
}

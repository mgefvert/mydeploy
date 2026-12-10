using System.Security.Cryptography;
using System.Text;
using DotNetCommons.Security;
using MySql.Data.MySqlClient;

namespace mydeploy.Tests;

[TestClass]
public class ConnectionOptionsTests
{
    [TestMethod]
    public void UsesTheLoginPathPortUnlessAPortIsGiven()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mydeploy-login-{Guid.NewGuid():N}.cnf");
        var previous = Environment.GetEnvironmentVariable("MYSQL_TEST_LOGIN_FILE");
        try
        {
            WriteLoginFile(path, "[tunnel]", "host = 127.0.0.1", "user = app", "password = \"secret\"", "port = 3307",
                "[plain]", "host = localhost", "user = app");
            Environment.SetEnvironmentVariable("MYSQL_TEST_LOGIN_FILE", path);

            var tunnel = Build(new ConnectionArgs { Connection = "tunnel", Database = "app" });
            Assert.AreEqual(3307u, tunnel.Port);
            Assert.AreEqual("127.0.0.1", tunnel.Server);
            Assert.AreEqual("secret", tunnel.Password);

            Assert.AreEqual(3310u, Build(new ConnectionArgs { Connection = "tunnel", Database = "app", Port = 3310 }).Port);
            Assert.AreEqual(3306u, Build(new ConnectionArgs { Connection = "plain", Database = "app" }).Port);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MYSQL_TEST_LOGIN_FILE", previous);
            File.Delete(path);
        }

        static MySqlConnectionStringBuilder Build(ConnectionArgs args) =>
            new(MySqlConnectionOptions.Build(args, new MySqlCnfReader()));
    }

    /// Writes a login file in the obfuscated format of mysql_config_editor.
    private static void WriteLoginFile(string path, params string[] lines)
    {
        var loginKey = RandomNumberGenerator.GetBytes(20);
        var key = new byte[16];
        for (var i = 0; i < loginKey.Length; i++)
            key[i % 16] ^= loginKey[i];

        using var writer = new BinaryWriter(File.Create(path));
        using var aes = Aes.Create();
        aes.Key = key;
        writer.Write(0);
        writer.Write(loginKey);
        foreach (var line in lines)
        {
            var bytes = aes.EncryptEcb(Encoding.UTF8.GetBytes(line), PaddingMode.PKCS7);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
    }
}

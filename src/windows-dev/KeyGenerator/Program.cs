using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

internal static class Program
{
    private static int Main()
    {
        var directory = FindKeyDirectory();
        Directory.CreateDirectory(directory);
        var privatePath = Path.Combine(directory, "auth-private.pem");
        var publicPath = Path.Combine(directory, "auth-public.pem");
        if (File.Exists(privatePath) || File.Exists(publicPath))
        {
            Console.Error.WriteLine("A key file already exists. Preserve the pair; use configure.py for service configuration.");
            return 1;
        }

        using var rsa = RSA.Create(3072);
        using var privateFile = CreateKeyFile(privatePath);
        using var publicFile = CreateKeyFile(publicPath);
        privateFile.Write(Encoding.UTF8.GetBytes(rsa.ExportPkcs8PrivateKeyPem()));
        publicFile.Write(Encoding.UTF8.GetBytes(rsa.ExportSubjectPublicKeyInfoPem()));
        Console.WriteLine($"Created development key pair in {directory}. Use configure.py to configure services.");
        return 0;
    }

    private static FileStream CreateKeyFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    private static string FindKeyDirectory([CallerFilePath] string sourceFile = "")
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(sourceFile) })
        {
            for (var directory = start is null ? null : new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "configure.py")) &&
                    File.Exists(Path.Combine(directory.FullName, "stack.py")))
                    return Path.Combine(directory.FullName, "keys");
            }
        }
        throw new InvalidOperationException("Run the key generator from its windows-dev checkout.");
    }
}

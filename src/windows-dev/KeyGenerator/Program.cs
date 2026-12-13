using System;
using System.IO;
using System.Security.Cryptography;

sealed class Program
{
    static void Main()
    {
        using (RSA rsa = RSA.Create(3072))
        {
            File.WriteAllText(
                "auth-private.pem",
                rsa.ExportPkcs8PrivateKeyPem()
            );

            File.WriteAllText(
                "auth-public.pem",
                rsa.ExportSubjectPublicKeyInfoPem()
            );
        }

        Console.WriteLine("RSA keys generated successfully.");
    }
}


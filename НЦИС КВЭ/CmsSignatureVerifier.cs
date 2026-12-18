using System.Diagnostics;
using System.Text;

public sealed class CmsSignatureVerifier
{
    private readonly string _opensslPath;

    public CmsSignatureVerifier()
    {
        _opensslPath = Environment.GetEnvironmentVariable("NCIS_OPENSSL")
            ?? @"C:\Program Files\Git\usr\bin\openssl.exe";
    }

    public bool Verify(string challenge, string base64Signature)
    {
        if (!File.Exists(_opensslPath))
            return false;
        try
        {
            var signature = Convert.FromBase64String(NormalizeBase64(base64Signature));
            if (signature.Length < 128)
                return false;

            var workDirectory = Path.Combine(Path.GetTempPath(), "ncis-kve-signatures");
            Directory.CreateDirectory(workDirectory);
            var id = Guid.NewGuid().ToString("N");
            var challengePath = Path.Combine(workDirectory, $"{id}.txt");
            var signaturePath = Path.Combine(workDirectory, $"{id}.p7s");
            var outputPath = Path.Combine(workDirectory, $"{id}.out");
            var certificatesPath = Path.Combine(workDirectory, $"{id}.pem");
            try
            {
                File.WriteAllBytes(challengePath, Encoding.UTF8.GetBytes(challenge));
                File.WriteAllBytes(signaturePath, signature);
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = _opensslPath,
                    ArgumentList =
                    {
                        "cms", "-verify", "-inform", "DER", "-binary",
                        "-content", challengePath,
                        "-in", signaturePath,
                        "-noverify", "-out", outputPath,
                        "-certsout", certificatesPath
                    },
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                });
                if (process is null)
                    return false;
                process.WaitForExit(30_000);
                if (!process.HasExited)
                {
                    process.Kill(true);
                    return false;
                }
                return process.ExitCode == 0
                    && File.Exists(outputPath)
                    && File.Exists(certificatesPath)
                    && File.ReadAllText(certificatesPath).Contains("BEGIN CERTIFICATE");
            }
            finally
            {
                foreach (var path in new[] { challengePath, signaturePath, outputPath, certificatesPath })
                    File.Delete(path);
            }
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string NormalizeBase64(string value)
    {
        var normalized = value.Trim().Replace('-', '+').Replace('_', '/');
        return normalized.Length % 4 == 0
            ? normalized
            : normalized.PadRight(normalized.Length + (4 - normalized.Length % 4), '=');
    }
}

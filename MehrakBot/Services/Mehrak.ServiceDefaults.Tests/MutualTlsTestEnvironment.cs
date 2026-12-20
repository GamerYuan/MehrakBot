using System.Diagnostics;

namespace Mehrak.ServiceDefaults.Tests;

/// <summary>
/// Generates one throw-away ML-DSA-87 PKI for the mTLS tests. The tests need
/// OpenSSL 3.5+ on Linux because that is the only stock configuration that
/// supports both ML-DSA certificates and the X25519MLKEM768 TLS group.
/// </summary>
[SetUpFixture]
public sealed class MutualTlsTestEnvironment
{
    private static readonly string[] Workloads =
    [
        "bot",
        "dashboard",
        "application",
        "image-processor"
    ];

    public static MutualTlsTestPki Pki { get; private set; } = null!;

    public static TestLeaf GetLeaf(string workload) => Pki.GetLeaf(Pki.RootCa, workload);

    [OneTimeSetUp]
    public void SetUp()
    {
        if (!OperatingSystem.IsLinux())
            RequireOrSkip("The mTLS socket tests require Linux with OpenSSL 3.5+.");

        var version = ReadOpenSslVersion();
        if (version is null || version < new Version(3, 5))
            RequireOrSkip($"OpenSSL 3.5+ is required for ML-DSA-87; found '{version?.ToString() ?? "none"}'.");

        if (!SupportsMlDsa87())
            RequireOrSkip("The installed OpenSSL does not support the ML-DSA-87 key algorithm.");

        Pki = new MutualTlsTestPki();
        foreach (var workload in Workloads)
            Pki.GetLeaf(Pki.RootCa, workload);
    }

    /// <summary>
    /// CI sets this flag so a runner that lacks Linux, OpenSSL 3.5+, or ML-DSA-87
    /// fails the fixture instead of silently skipping it. Local runs without the
    /// flag keep the skip behavior on unsupported platforms.
    /// </summary>
    private static bool IsStrictFixture =>
        string.Equals(Environment.GetEnvironmentVariable("MEHRAK_MTLS_FIXTURE_STRICT"), "true",
            StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Environment.GetEnvironmentVariable("MEHRAK_MTLS_FIXTURE_STRICT"), "1",
            StringComparison.Ordinal);

    private static void RequireOrSkip(string message)
    {
        if (IsStrictFixture)
            Assert.Fail(message);

        Assert.Ignore(message);
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        Pki?.Dispose();
    }

    private static Version? ReadOpenSslVersion()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("openssl")
            {
                ArgumentList = { "version" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (process is null)
                return null;

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(10_000);
            if (process.ExitCode != 0)
                return null;

            // "OpenSSL 3.5.5 27 Jan 2026"
            var parts = output.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 && Version.TryParse(parts[1], out var version) ? version : null;
        }
        catch (Exception ex) when (ex is not AssertionException)
        {
            return null;
        }
    }

    private static bool SupportsMlDsa87()
    {
        var probePath = Path.Combine(Path.GetTempPath(), $"mehrak-mldsa-probe-{Guid.NewGuid():N}.pem");
        try
        {
            using var process = Process.Start(new ProcessStartInfo("openssl")
            {
                ArgumentList =
                {
                    "genpkey", "-algorithm", "ML-DSA-87", "-out", probePath
                },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (process is null)
                return false;

            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit(30_000);
            return process.ExitCode == 0 && File.Exists(probePath);
        }
        finally
        {
            if (File.Exists(probePath))
                File.Delete(probePath);
        }
    }
}

/// <summary>
/// A disposable private CA and leaf factory. Keys stay in a private temporary
/// directory and are never written to the repository or the test log.
/// </summary>
public sealed class MutualTlsTestPki : IDisposable
{
    private readonly string m_Root = Path.Combine(
        Path.GetTempPath(),
        $"mehrak-mtls-{Guid.NewGuid():N}");

    private readonly Dictionary<string, TestCa> m_Cas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TestLeaf> m_Leaves = new(StringComparer.Ordinal);

    public MutualTlsTestPki()
    {
        Directory.CreateDirectory(m_Root);
        RootCa = CreateCa("root");
    }

    public TestCa RootCa { get; }

    public TestCa CreateCa(string name)
    {
        if (m_Cas.TryGetValue(name, out var existing))
            return existing;

        var keyPath = Path.Combine(m_Root, $"{name}-key.pem");
        var certificatePath = Path.Combine(m_Root, $"{name}.pem");
        Run("req",
            "-x509", "-new", "-newkey", "mldsa87", "-nodes",
            "-keyout", keyPath,
            "-out", certificatePath,
            "-days", "2",
            "-subj", $"/CN=Mehrak mTLS test {name} CA",
            "-addext", "basicConstraints=critical,CA:TRUE",
            "-addext", "keyUsage=critical,keyCertSign,cRLSign");

        var ca = new TestCa(name, certificatePath, keyPath);
        m_Cas.Add(name, ca);
        return ca;
    }

    public TestCa CreateIntermediate(TestCa issuer, string name)
    {
        var certificatePath = Path.Combine(m_Root, $"{name}.pem");
        var keyPath = Path.Combine(m_Root, $"{name}-key.pem");
        var csrPath = Path.Combine(m_Root, $"{name}.csr");
        var extensionPath = Path.Combine(m_Root, $"{name}.ext");
        File.WriteAllLines(extensionPath,
            ["basicConstraints=critical,CA:TRUE,pathlen:0", "keyUsage=critical,keyCertSign,cRLSign"]);
        Run("req", "-new", "-newkey", "mldsa87", "-nodes",
            "-keyout", keyPath, "-out", csrPath, "-subj", $"/CN=Mehrak mTLS test {name} CA");
        Run("x509", "-req", "-in", csrPath,
            "-CA", issuer.CertificatePath, "-CAkey", issuer.PrivateKeyPath, "-CAcreateserial",
            "-days", "2", "-out", certificatePath, "-extfile", extensionPath);
        return new TestCa(name, certificatePath, keyPath);
    }

    public TestLeaf GetLeaf(TestCa ca, string role) => role switch
    {
        "bot" or "dashboard" => CreateLeaf(ca, role, role, "clientAuth",
            callerUris: [$"urn:mehrak:service:{role}"]),
        "application" => CreateLeaf(ca, role, role, "serverAuth,clientAuth",
            callerUris: ["urn:mehrak:service:application"]),
        "image-processor" => CreateLeaf(ca, role, role, "serverAuth"),
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, null)
    };

    public TestLeaf AddChainToBundle(TestLeaf leaf, string chainPem)
    {
        var path = Path.ChangeExtension(leaf.Pkcs12Path, ".chain.p12");
        Run("pkcs12", "-export", "-out", path,
            "-inkey", leaf.PrivateKeyPath, "-in", leaf.CertificatePath,
            "-certfile", chainPem, "-passout", $"pass:{leaf.Password}");
        return leaf with { Pkcs12Path = path };
    }

    public string CombineCaCertificates(string name, params TestCa[] issuers)
    {
        var path = Path.Combine(m_Root, $"{name}.pem");
        File.WriteAllText(path, string.Join(Environment.NewLine,
            issuers.Select(issuer => File.ReadAllText(issuer.CertificatePath))));
        return path;
    }

    public TestLeaf CreateLeaf(
        TestCa ca,
        string keyName,
        string dnsName,
        string enhancedKeyUsage,
        string password = "",
        params string[] callerUris)
    {
        var cacheKey = $"{ca.Name}/{keyName}/{dnsName}/{enhancedKeyUsage}/{password}/{string.Join(",", callerUris)}";
        if (m_Leaves.TryGetValue(cacheKey, out var existing))
            return existing;

        var keyPath = Path.Combine(m_Root, $"{ca.Name}-{keyName}-key.pem");
        var certificatePath = Path.Combine(m_Root, $"{ca.Name}-{keyName}.pem");
        var csrPath = Path.Combine(m_Root, $"{ca.Name}-{keyName}.csr");
        var extensionPath = Path.Combine(m_Root, $"{ca.Name}-{keyName}.ext");
        var pkcs12Path = Path.Combine(m_Root, $"{ca.Name}-{keyName}.p12");

        Run("req", "-new", "-newkey", "mldsa87", "-nodes",
            "-keyout", keyPath, "-out", csrPath,
            "-subj", $"/CN={keyName}");

        var alternateNames = string.Join(",", new[] { $"DNS:{dnsName}", "DNS:localhost", "IP:127.0.0.1" }
            .Concat(callerUris.Select(uri => $"URI:{uri}")));
        var extensionLines = new List<string>
        {
            "basicConstraints=critical,CA:FALSE",
            "keyUsage=critical,digitalSignature"
        };
        if (!string.IsNullOrWhiteSpace(enhancedKeyUsage))
            extensionLines.Add($"extendedKeyUsage={enhancedKeyUsage}");
        extensionLines.Add($"subjectAltName={alternateNames}");
        File.WriteAllText(extensionPath, string.Join(Environment.NewLine, extensionLines));

        Run("x509", "-req", "-in", csrPath,
            "-CA", ca.CertificatePath, "-CAkey", ca.PrivateKeyPath, "-CAcreateserial",
            "-days", "2", "-out", certificatePath, "-extfile", extensionPath);

        Run("pkcs12", "-export", "-out", pkcs12Path,
            "-inkey", keyPath, "-in", certificatePath, "-passout", $"pass:{password}");

        var leaf = new TestLeaf(keyName, certificatePath, keyPath, pkcs12Path, password);
        m_Leaves.Add(cacheKey, leaf);
        return leaf;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(m_Root))
                Directory.Delete(m_Root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup of the private temporary PKI.
        }
    }

    private static void Run(string command, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("openssl")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(command);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start openssl.");

        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException($"openssl {command} timed out.");
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"openssl {command} failed with exit code {process.ExitCode}: {stderr}{stdout}");
    }
}

public sealed record TestCa(string Name, string CertificatePath, string PrivateKeyPath);

public sealed record TestLeaf(
    string Name,
    string CertificatePath,
    string PrivateKeyPath,
    string Pkcs12Path,
    string Password);

using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CourierTracking.Infrastructure.Security;

/// <summary>
/// Stores the Data Protection key ring in SQL Server (table <c>DataProtectionKeys</c>).
/// <para>
/// In the Web app the keys protect the sign-in cookie, antiforgery tokens and Blazor component state. Kept only on local
/// disk (the default), they are lost when a container is replaced: everyone is signed out and open forms fail. In the
/// database they survive restarts and are shared by every instance. The API uses the same table under its own
/// application name, so neither app can read the other's protected data. Both apps read the whole table, so when keys
/// are encrypted with a certificate, give both apps the same certificate.
/// </para>
/// <para>
/// Anyone who can read that table could forge cookies, so outside Development configure a certificate to encrypt the
/// keys at rest: <c>DataProtection:CertificatePath</c> (a .pfx file) and <c>DataProtection:CertificatePassword</c>
/// (from a secret store or environment variable, never appsettings.json). Startup stops if a configured certificate
/// cannot be loaded, rather than silently storing keys unencrypted.
/// </para>
/// </summary>
public static class DataProtectionSetup
{
    public static IServiceCollection AddCourierDataProtection(this IServiceCollection services, IConfiguration configuration, string applicationName)
    {
        var builder = services.AddDataProtection()
            .SetApplicationName(applicationName)
            .PersistKeysToDbContext<AppDbContext>();

        var path = configuration["DataProtection:CertificatePath"];
        if (!string.IsNullOrWhiteSpace(path))
        {
            if (!File.Exists(path))
                throw new InvalidOperationException($"DataProtection:CertificatePath points to a file that does not exist: {path}");
            X509Certificate2 certificate;
            try
            {
                certificate = X509CertificateLoader.LoadPkcs12FromFile(path, configuration["DataProtection:CertificatePassword"]);
            }
            catch (System.Security.Cryptography.CryptographicException ex)
            {
                throw new InvalidOperationException("The Data Protection certificate could not be loaded. Check DataProtection:CertificatePassword.", ex);
            }
            if (!certificate.HasPrivateKey)
                throw new InvalidOperationException("The Data Protection certificate has no private key.");
            builder.ProtectKeysWithCertificate(certificate);
        }
        return services;
    }
}

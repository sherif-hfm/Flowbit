using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Flowbit.BrowserTests.Infrastructure;
using Xunit;

namespace Flowbit.BrowserAcceptanceTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WebhookAcceptanceCollection : ICollectionFixture<WebhookAcceptanceFixture>
{
    public const string Name = "webhook-worker-stack";
}

/// <summary>
/// The webhook scenarios' own stack (INT-02): a key ring wrapped by a certificate made for this run, delivery on
/// every Worker, loopback HTTP receivers allowed (the hosts run in Development), and a receiver that the fixture
/// starts first and owns. The certificate's folder is deleted when the stack is disposed.
/// </summary>
public sealed class WebhookAcceptanceFixture : IAsyncLifetime
{
    private string? certificateDirectory;

    public BrowserStackFixture Stack { get; private set; } = null!;
    public WebhookReceiverService Receiver { get; } = new();

    public async Task InitializeAsync()
    {
        await Receiver.StartAsync();
        try
        {
            certificateDirectory = Directory.CreateTempSubdirectory("flowbit-webhook-acceptance-").FullName;
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var certificatePath = Path.Combine(certificateDirectory, "webhook-keys.pfx");
            using (var rsa = RSA.Create(2048))
            {
                var request = new CertificateRequest(
                    "CN=Flowbit webhook key ring (browser acceptance)", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
                await File.WriteAllBytesAsync(certificatePath, certificate.Export(X509ContentType.Pfx, password));
            }

            Stack = BrowserStackFixture.CreateForAcceptance(new()
            {
                ApiHostDirectory = Environment.GetEnvironmentVariable("FLOWBIT_ACCEPTANCE_API_HOST"),
                UiHostDirectory = Environment.GetEnvironmentVariable("FLOWBIT_ACCEPTANCE_UI_HOST"),
                WorkerHostDirectory = Environment.GetEnvironmentVariable("FLOWBIT_ACCEPTANCE_WORKER_HOST"),
                ArtifactRoot = Environment.GetEnvironmentVariable("FLOWBIT_ACCEPTANCE_ARTIFACT_ROOT"),
                HostSettings = new Dictionary<string, string>
                {
                    ["Webhooks__KeyProtection__CertificatePath"] = certificatePath,
                    ["Webhooks__KeyProtection__CertificatePassword"] = password,
                    ["Webhooks__Network__AllowLoopbackHttp"] = "true",
                    ["Webhooks__DeliveryEnabled"] = "true",
                },
            });
            await Stack.InitializeAsync();
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        try
        {
            if (Stack is not null) await Stack.DisposeAsync();
        }
        finally
        {
            await Receiver.DisposeAsync();
            if (certificateDirectory is not null && Directory.Exists(certificateDirectory))
            {
                Directory.Delete(certificateDirectory, recursive: true);
            }
        }
    }
}

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Mehrak.AppHost.Tests;

[TestFixture]
[Parallelizable(ParallelScope.Self)]
internal sealed class MtlsEndpointModelTests
{
    [TestCase("application", 12001)]
    [TestCase("image-processor", 13001)]
    public void MtlsServerResourcesExposeOnlyTheUnproxiedHealthEndpoint(string resourceName, int healthPort)
    {
        var builder = AppHostProgram.CreateBuilder([]);
        var resource = GetResource(builder, resourceName);
        var endpoints = resource.Annotations.OfType<EndpointAnnotation>().ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(endpoints, Has.Length.EqualTo(1),
                $"Unexpected endpoint annotations: {Describe(endpoints)}");
            Assert.That(endpoints[0]!.Name, Is.EqualTo("health"));
            Assert.That(endpoints[0]!.Port, Is.EqualTo(healthPort));
            Assert.That(endpoints[0]!.TargetPort, Is.EqualTo(healthPort));
            Assert.That(endpoints[0]!.UriScheme, Is.EqualTo("http"));
            Assert.That(endpoints[0]!.IsProxied, Is.False);
            Assert.That(endpoints, Has.None.Matches<EndpointAnnotation>(
                    endpoint => endpoint!.Port == healthPort - 1),
                $"The mTLS listener port must not be projected as a plaintext endpoint: {Describe(endpoints)}");
        });
    }

    private static IResourceWithEndpoints GetResource(IDistributedApplicationBuilder builder, string name) =>
        builder.Resources.OfType<IResourceWithEndpoints>().Single(resource => resource.Name == name);

    private static string Describe(IEnumerable<EndpointAnnotation> endpoints) =>
        string.Join(
            ", ",
            endpoints.Select(endpoint =>
                $"{endpoint!.Name ?? "<unnamed>"}:{endpoint.Port?.ToString() ?? "<dynamic>"}/" +
                $"{endpoint.TargetPort?.ToString() ?? "<dynamic>"} " +
                $"scheme={endpoint.UriScheme} proxied={endpoint.IsProxied}"));
}

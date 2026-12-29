using NUnit.Framework;
using System.ComponentModel.Composition;
using System.Reflection;
using System.Runtime.InteropServices;

namespace NightManager.Plugin.Tests {
    public class PluginTests {
        [Test]
        public void ManifestHasValidIdentityAndHostBaseline() {
            var plugin = new Plugin();
            Assert.That(Guid.TryParse(plugin.Identifier, out _), Is.True);
            Assert.That(plugin.Name, Is.Not.Empty);
            // Each build names the oldest NINA of its own line: the NINA 3.2 build 3.2.0.9001, the NINA 3.3 build 3.3.0.1060.
            // The NINA 3.2 build is the .NET 8 one, the NINA 3.3 build the .NET 10 one (Directory.Build.props).
            var framework = typeof(PluginTests).Assembly.GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()?.FrameworkName ?? "";
            var expected = framework.Contains("v8.0") ? "3.2.0.9001" : "3.3.0.1060";
            Assert.That(plugin.MinimumApplicationVersion.ToString(), Is.EqualTo(expected), $"built for {framework}");
            Assert.That(typeof(Plugin).GetCustomAttributes<ExportAttribute>().Single().ContractType,
                Is.EqualTo(typeof(NINA.Plugin.Interfaces.IPluginManifest)));
        }
        [Test]
        public void AssemblyMetadataUsesDisplayNameAndDisablesComExposure() {
            var assembly = typeof(Plugin).Assembly;
            Assert.Multiple(() => {
                Assert.That(assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product, Is.EqualTo(new Plugin().Name));
                Assert.That(assembly.GetCustomAttribute<ComVisibleAttribute>()?.Value, Is.False);
            });
        }
    }
}

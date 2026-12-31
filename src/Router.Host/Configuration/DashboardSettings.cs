using System.Security.Cryptography;
using System.Text;

namespace Router.Host.Configuration;

internal sealed record DashboardUpdate(string PluginKey, string? Address, string Revision, bool? Monitoring = null);

internal static class DashboardSettings
{
    internal const string Section = "Plugins:Magpie:Dashboards";
    internal const string MonitoringSection = "Plugins:Magpie:DashboardMonitoring";

    internal static bool Monitoring(IConfiguration configuration, string pluginKey)
        => bool.TryParse(configuration[MonitoringSection + ":" + pluginKey], out var enabled) && enabled;

    internal static string? Destination(IConfiguration configuration, string pluginKey)
    {
        var value = configuration[Section + ":" + pluginKey]?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    internal static string Revision(string? address) => address is null ? "" :
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(address)));

    internal static Uri? Parse(string address)
        => address.Length <= 2048 && !address.Contains('\\') && !address.Any(char.IsControl) &&
           Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
           uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? new Uri(uri.AbsoluteUri.TrimEnd('/') + "/") : null;
}

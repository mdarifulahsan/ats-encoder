using System.Net.Http.Json;

namespace AtsEncoder.Core;

public sealed record UpdateInfo(string Version, string? Released, string? Url, List<string>? Notes);

/// <summary>Fetches a small JSON file over HTTPS and sends no identifiers.</summary>
public static class UpdateChecker
{
    /// <summary>Off in the MSIX package, which Windows or the Store updates.</summary>
    public static bool IsConfigured => BuildInfo.UpdateUrl is not null && !AppPackage.IsPackaged;

    /// <summary>Returns the newer version, or null if this one is the latest. Throws if the check fails.</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        if (BuildInfo.UpdateUrl is not string url) throw new InvalidOperationException("The update check isn't set up yet.");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ATSEncoder");
        var info = await http.GetFromJsonAsync<UpdateInfo>(url, JsonFile.Options, ct).ConfigureAwait(false);
        return info is not null && BuildInfo.CompareVersions(info.Version, BuildInfo.Version) > 0 ? info : null;
    }
}

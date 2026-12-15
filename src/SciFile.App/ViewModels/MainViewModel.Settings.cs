using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using SciFile.App.Presentation;
using SciFile.App.Workflows;
using SciFile.App.Services;
using SciFile.Core.Domain;
using SciFile.Core.Scanning;
using SciFile.Core.Search;
using SciFile.Core.Services;


namespace SciFile.App.ViewModels;

public sealed partial class MainViewModel
{
    public IReadOnlyList<ExternalAppConfig> GetMatchingExternalApps(string? extension)
    {
        string normalizedExt = string.IsNullOrWhiteSpace(extension) ? string.Empty : extension.Trim().ToLowerInvariant();
        var matched = new List<ExternalAppConfig>();
        foreach (ExternalAppConfig app in _externalApps)
        {
            string[] tokens = app.Extensions.Split(new[] { ',', '，', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length == 0 || tokens.Contains("*") ||
                (!string.IsNullOrEmpty(normalizedExt) && tokens.Any(t =>
                {
                    string norm = t.StartsWith('.') ? t.ToLowerInvariant() : "." + t.ToLowerInvariant();
                    return norm == normalizedExt;
                })))
            {
                matched.Add(app);
            }
        }
        return matched;
    }

    public async Task SaveExternalAppsAsync(IReadOnlyList<ExternalAppConfig> apps)
    {
        _externalApps = apps.ToList();
        if (_settings is not null)
        {
            await _settings.SetJsonAsync(SettingsService.ExternalAppsKey, _externalApps);
        }
        StatusText = $"已保存 {_externalApps.Count} 个外部应用配置";
    }

}

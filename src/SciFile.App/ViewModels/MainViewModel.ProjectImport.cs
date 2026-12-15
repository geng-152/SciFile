using SciFile.Core.Domain;
using SciFile.Core.Projects;

namespace SciFile.App.ViewModels;

public sealed partial class MainViewModel
{
    internal sealed record DropImportOutcome(ProjectImportResult Transfer, long[] Records,
        IReadOnlyList<string> Unregistered, string? RegistrationError = null);

    internal async Task<IReadOnlySet<string>> GetRegisteredImportPathKeysAsync()
    {
        if (_lifecycle is not { } lifecycle) return new HashSet<string>();
        return await Task.Run(() => lifecycle.GetRegisteredImportPathKeysAsync(_projectLifetime.Token));
    }

    internal async Task<DropImportOutcome?> ImportDroppedFilesAsync(ProjectImportPlan plan,
        IProgress<ProjectImportProgress> progress, CancellationToken cancellationToken)
    {
        if (_lifecycle is not { } lifecycle || _scanner is not { } scanner || CurrentProject is not { } project ||
            IsReadOnly || IsProjectBusy || IsTrashView ||
            PathNormalizer.ToPathKey(project.RootPath) != PathNormalizer.ToPathKey(plan.ProjectRoot))
            return null;

        using var importing = TrackProjectImport();
        if (!await TryLeaveFieldEditAsync()) return null;
        if (!await FlushPendingDetailSaveAsync()) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _projectLifetime.Token);
        var transfer = await Task.Run(() => ProjectImportService.CopyAsync(plan, progress, linked.Token,
            async (path, ct) => (await lifecycle.CheckManualAddFileAsync(path, ct)).ExistingObjectId is not null, StorageGuard));
        if (transfer.AvailableFiles.Count == 0) return new(transfer, [], []);

        // A cancellation stops copying. Complete registration for already published files.
        IReadOnlyDictionary<string, long> resolved;
        try
        {
            await Task.Run(() => scanner.RefreshSingleFilesAsync(transfer.AvailableFiles, cancellationToken: _projectLifetime.Token));
            resolved = await Task.Run(() => lifecycle.ResolveImportedFilesAsync(transfer.AvailableFiles, _projectLifetime.Token));
        }
        catch (Exception ex)
        {
            return new(transfer, [], transfer.AvailableFiles, $"未能将文件添加到项目列表：{Presentation.FailureText.Describe(ex)}");
        }
        var records = new List<long>();
        var unregistered = new List<string>();
        foreach (string file in transfer.AvailableFiles)
        {
            if (resolved.TryGetValue(PathNormalizer.ToPathKey(file), out long id)) records.Add(id);
            else unregistered.Add(file);
        }
        await ReloadFilterOptionsAsync();
        await LoadFilesAsync(SelectedItem?.ObjectId);
        return new(transfer, records.Distinct().ToArray(), unregistered);
    }
}

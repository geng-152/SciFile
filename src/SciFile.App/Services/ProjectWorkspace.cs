using System.IO;
using SciFile.App.ViewModels;
using SciFile.Core.Data;
using SciFile.Core.Domain;
using SciFile.Core.Projects;
using SciFile.Core.Scanning;
using SciFile.Core.Search;
using SciFile.Core.Services;

namespace SciFile.App.Services;

/// <summary>Owns all state that must never be reused by another research project.</summary>
internal sealed class ProjectWorkspace : IAsyncDisposable
{
    private readonly ProjectLayout _layout;
    private readonly bool _readOnly;
    private readonly SqliteConnectionFactory _factory;
    private DirectoryInfo? _archiveView;
    private SqliteWriteQueue? _queue;
    private WorkspaceWatcherService? _watcher;
    private readonly EditingSessionTracker _editingSessions = new();
    public MainViewModel ViewModel { get; }

    private ProjectWorkspace(ProjectLayout layout, bool readOnly, SqliteConnectionFactory factory)
    {
        _layout = layout;
        _readOnly = readOnly;
        _factory = factory;
        ViewModel = new(new ThumbnailCacheService(Path.Combine(layout.CacheDirectory, "thumbs"), factory.StorageGuard),
            Path.Combine(layout.CacheDirectory, "backup-keep"));
    }

    public static async Task<ProjectWorkspace> OpenAsync(ProjectLayout layout, bool readOnly,
        IProgress<ScanProgressReport>? progress = null, CancellationToken cancellationToken = default,
        string? expectedId = null, bool backgroundCheck = false, OpenedProject? checkedProject = null)
    {
        var storage = await Task.Run(() => ProjectStorage.Inspect(layout.Root), cancellationToken);
        checkedProject?.Storage?.RequireSame(storage);
        if (storage.WarningKey != null && checkedProject?.Storage == null && !readOnly)
            throw new InvalidOperationException("请通过「打开已有项目」确认存储位置。");
        if (!layout.HasManifest)
        {
            throw new InvalidDataException(
                $"找不到项目信息，请检查文件夹是否完整。\n文件夹：{layout.Root}\n请在项目管理中重新指定项目位置，或打开解压出的备份文件夹。");
        }

        layout.RequireDatabase();
        var manifest = await layout.ReadManifestAsync(cancellationToken);
        if (manifest.PendingBackupId is not null)
            throw new InvalidDataException("请使用「打开已有项目」核对解压后的备份。");
        if (expectedId is not null && manifest.ProjectId != expectedId)
            throw new InvalidDataException("此处的项目与本机列表中记住的项目不同，请从欢迎页重新打开项目文件夹。");
        DirectoryInfo? temporary = null;
        if (readOnly)
        {
            temporary = Directory.CreateTempSubdirectory("SciFile-archive-");
            try
            {
                layout = await Task.Run(() => layout.CreateArchiveViewAsync(temporary.FullName, cancellationToken), cancellationToken);
            }
            catch
            {
                temporary.Delete(true);
                throw;
            }
        }
        var factory = new SqliteConnectionFactory(layout.DatabasePath, pooling: !readOnly, createIfMissing: false, readOnly: readOnly)
        {
            StorageGuard = readOnly ? null : new ProjectStorageGuard(layout)
        };
        if (!readOnly) await Task.Run(() => layout.RequireCurrentDatabaseAsync(cancellationToken, checkedProject), cancellationToken);
        var workspace = new ProjectWorkspace(layout, readOnly, factory) { _archiveView = temporary };
        try
        {
            await workspace.BindAsync(progress, cancellationToken, backgroundCheck && expectedId is not null);
            return workspace;
        }
        catch
        {
            await workspace.DisposeAsync();
            throw;
        }
    }

    private async Task BindAsync(IProgress<ScanProgressReport>? progress, CancellationToken cancellationToken, bool backgroundCheck)
    {
        _queue = new(_factory);
        if (_readOnly) _queue.SetReadOnly(true);
        _watcher = new();
        if (_factory.StorageGuard is { } guard)
        {
            ViewModel.StorageGuard = guard;
            guard.Disconnected += ViewModel.OnStorageDisconnected;
            _watcher.WatcherUnavailable += _ => guard.IsCurrent();
        }
        var lifecycle = new FileLifecycleService(_factory, _queue, _layout);
        var metadata = new MetadataService(_factory, _queue);
        if (!_readOnly)
        {
            await metadata.NormalizeLegacyTagPathsAsync();
        }
        var entities = new EntityService(_factory, _queue);
        var derivations = new DerivationService(_factory, _queue);
        var settings = new SettingsService(_factory, _queue);
        var scanner = new DirectoryScanner(_factory, _queue, selfExcludedDirs: [_layout.ScifileDirectory],
            projectRoot: _layout.Root, editingSessions: _editingSessions, derivationService: derivations);
        ViewModel.BindEditingSessions(_editingSessions);
        ViewModel.BindServices(lifecycle,
            scanner,
            new SearchService(_factory), _watcher,
            metadata, entities, new FileLinkService(_factory, _queue), derivations,
            new CollectionService(_factory, _queue), new SessionUndoService(_factory, _queue),
            new CaptionSummaryService(metadata, derivations),
            new RelocationCandidateService(_factory), new CoverService(_factory, _queue, _layout.CoversDirectory),
            settings);
        var queue = _queue;
        ViewModel.BindGraph(() => queue.GraphRevision, new RelationGraphService(_layout).ReadSnapshotAsync);
        ViewModel.IsReadOnly = _readOnly;
        if (!_readOnly)
        {
            var roots = await lifecycle.GetScanRootsAsync(cancellationToken);
            bool sameRoot = roots.Any(r => r.IsEnabled && r.EntryType == "dir" && r.RootPathKey == PathNormalizer.ToPathKey(_layout.Root));
            if (!sameRoot && roots.Any(r => r.IsEnabled))
                throw new InvalidDataException("项目位置有变化，请使用「打开已有项目」核对新位置。");
            await lifecycle.EnsureProjectScanRootAsync(_layout.Root, cancellationToken);
            if (backgroundCheck && sameRoot)
            {
                ViewModel.PrepareCheck(_queue);
                return;
            }
            // 打开项目时先核对一次项目文件夹；新项目首次打开也在这里首次纳入文件。
            ViewModel.HoldInitialChanges();
            _watcher.UpdateWatchedRoots(await lifecycle.GetScanRootsAsync(cancellationToken));
            var summary = await scanner.RefreshDirectoryAsync(_layout.Root, progress: progress,
                cancellationToken: cancellationToken, allowAutoAcknowledge: false);
            await ViewModel.FinishInitialScanAsync(_layout.Root, _queue, summary, cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory.StorageGuard is { } guard)
            guard.Disconnected -= ViewModel.OnStorageDisconnected;
        ViewModel.StopProjectWork();
        _editingSessions.Clear();
        _watcher?.Dispose(); _watcher = null;
        try
        {
            await Task.WhenAll(ViewModel.StopThumbnailsAsync(), ViewModel.SortSave, ViewModel.Reconciliation,
                ViewModel.DrainRequestsAsync());
        }
        finally
        {
            if (_queue is not null) { await _queue.DisposeAsync(); _queue = null; }
            if (_archiveView is not null)
            {
                try { _archiveView.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                _archiveView = null;
            }
            else _factory.ClearPool();
        }
    }
}

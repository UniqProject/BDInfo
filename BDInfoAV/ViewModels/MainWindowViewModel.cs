//============================================================================
// BDInfo - Blu-ray Video and Audio Analysis Tool
// Copyright © 2010 Cinema Squid
//
// This library is free software; you can redistribute it and/or
// modify it under the terms of the GNU Lesser General Public
// License as published by the Free Software Foundation; either
// version 2.1 of the License, or (at your option) any later version.
//
// This library is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU
// Lesser General Public License for more details.
//
// You should have received a copy of the GNU Lesser General Public
// License along with this library; if not, write to the Free Software
// Foundation, Inc., 59 Temple Place, Suite 330, Boston, MA  02111-1307  USA
//=============================================================================

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BDInfo.DataTypes;
using BDInfo.Views;
using BDInfoLib;
using BDInfoLib.BDROM;
using MsBox.Avalonia;
using MsBox.Avalonia.Enums;
using ReactiveUI;
using ReactiveUI.Primitives;

namespace BDInfo.ViewModels;

public class ScanBDROMState
{
    public long TotalBytes;
    public long FinishedBytes;
    public DateTime TimeStarted = DateTime.Now;
    public TSStreamFile StreamFile;
    public Dictionary<string, List<TSPlaylistFile>> PlaylistMap = new();
    public Exception Exception;
}

public class ScanBDROMResult
{
    public Exception ScanException = new("Scan has not been run.");
    public Dictionary<string, Exception> FileExceptions = new();
}

public class MainWindowViewModel : ViewModelBase, IDisposable
{
    public ReactiveCommand<RxVoid, RxVoid> OpenReportWindow { get; }

    private BDROM _bdRom;
    internal BDROM BdRom => _bdRom;
    internal ScanBDROMResult ScanResult => _scanResult;
    public bool IsImage { get; set; }

    private bool _popupVisible;
    private string _summary = string.Empty;
        
    private PlayListFileItem _selectedPlaylist = new();
    private int? _selectedPlaylistIndex = -1;
    private double? _scanProgress = 0;
    private string _processedFile = string.Empty;
    private TimeSpan _elapsedTime = TimeSpan.Zero;
    private TimeSpan _remainingTime = TimeSpan.Zero;
    private bool _isScanRunning;
    private bool _showConfig;
        

    private BackgroundWorker _scanBDROMWorker;
    private BackgroundWorker _initBDROMWorker;
    private bool _abortScan;
    private TSStreamFile _streamFile;
    private HashSet<TSPlaylistFile> _activeScanPlaylists;
    private int _customPlaylistCount = 0;
    private ScanBDROMResult _scanResult = new();


    private AvaloniaList<PlayListFileItem> _playlistFiles = new();
    private AvaloniaList<StreamClipItem> _streamFiles = new();
    private AvaloniaList<StreamFileItem> _streams = new();

    public string WindowTitle => $"BDInfo {ToolBox.GetApplicationVersion()}";

    public Avalonia.Controls.WindowState WindowState
    {
        get => BDInfoSettings.WindowState;
        set
        {
            BDInfoSettings.WindowState = value;
            this.RaisePropertyChanged();
        }
    }

    public Avalonia.Size WindowSize => BDInfoSettings.WindowSize;

    public AvaloniaList<PlayListFileItem> PlaylistFiles
    {
        get => _playlistFiles;
        set
        {
            this.RaiseAndSetIfChanged(ref _playlistFiles, value);
            this.RaisePropertyChanged();
        }
    }

    public IReadOnlyList<AppTheme> AvailableThemes { get; } =
    [
        AppTheme.Light,
        AppTheme.Dark,
        AppTheme.System
    ];

    public AppTheme SelectedTheme
    {
        get => BDInfoSettings.Theme;
        set
        {
            if (BDInfoSettings.Theme == value) return;
            BDInfoSettings.Theme = value;
            App.ApplyTheme(value);
            this.RaisePropertyChanged();
        }
    }

    public bool DisplayChapterCount
    {
        get => BDInfoSettings.DisplayChapterCount;
        set
        {
            BDInfoSettings.DisplayChapterCount = value;
            this.RaisePropertyChanged();
        }
    }
    public bool StreamSizesHR
    {
        get => BDInfoSettings.SizeFormatHR;
        set
        {
            BDInfoSettings.SizeFormatHR = value;
            this.RaisePropertyChanged();
        }
    }

    public bool GenerateStreamDiagnostics
    {
        get => BDInfoSettings.GenerateStreamDiagnostics;
        set
        {
            BDInfoSettings.GenerateStreamDiagnostics = value;
            this.RaisePropertyChanged();
        }
    }

    public bool AutosaveReport
    {
        get => BDInfoSettings.AutosaveReport;
        set
        {
            BDInfoSettings.AutosaveReport = value;
            this.RaisePropertyChanged();
        }
    }

    public bool UseImagePrefix
    {
        get => BDInfoSettings.UseImagePrefix;
        set
        {
            BDInfoSettings.UseImagePrefix = value;
            this.RaisePropertyChanged();
        }
    }

    public string UseImagePrefixValue
    {
        get => BDInfoSettings.UseImagePrefixValue;
        set
        {
            BDInfoSettings.UseImagePrefixValue = value;
            this.RaisePropertyChanged();
        }
    }

    public bool GenerateTextSummary
    {
        get => BDInfoSettings.GenerateTextSummary;
        set
        {
            BDInfoSettings.GenerateTextSummary = value;
            this.RaisePropertyChanged();
        }
    }

    public bool ExtendedStreamDiagnostics
    {
        get => BDInfoLibSettings.ExtendedStreamDiagnostics;
        set
        {
            BDInfoLibSettings.ExtendedStreamDiagnostics = value;
            this.RaisePropertyChanged();
        }
    }

    public bool EnableSSIF
    {
        get => BDInfoLibSettings.EnableSSIF;
        set
        {
            BDInfoLibSettings.EnableSSIF = value;
            this.RaisePropertyChanged();
        }
    }

    public bool FilterLoopingPlaylists
    {
        get => BDInfoLibSettings.FilterLoopingPlaylists;
        set
        {
            BDInfoLibSettings.FilterLoopingPlaylists = value;
            this.RaisePropertyChanged();
        }
    }

    public bool FilterShortPlaylists
    {
        get => BDInfoLibSettings.FilterShortPlaylists;
        set
        {
            BDInfoLibSettings.FilterShortPlaylists = value;
            this.RaisePropertyChanged();
        }
    }

    public int FilterShortPlaylistsValue
    {
        get => BDInfoLibSettings.FilterShortPlaylistsValue;
        set
        {
            BDInfoLibSettings.FilterShortPlaylistsValue = value;
            this.RaisePropertyChanged();
        }
    }

    public bool KeepStreamOrder
    {
        get => BDInfoLibSettings.KeepStreamOrder;
        set
        {
            BDInfoLibSettings.KeepStreamOrder = value;
            this.RaisePropertyChanged();
        }
    }

    public AvaloniaList<StreamClipItem> StreamFiles
    {
        get => _streamFiles;
        set => this.RaiseAndSetIfChanged(ref _streamFiles, value);
    }

    public AvaloniaList<StreamFileItem> Streams
    {
        get => _streams;
        set => this.RaiseAndSetIfChanged(ref _streams, value);
    }

    public string Folder
    {
        get => BDInfoSettings.LastPath;
        set
        {
            BDInfoSettings.LastPath = value;
            this.RaisePropertyChanged();
        }
    }

    public string DiscSummary
    {
        get => _summary;
        set => this.RaiseAndSetIfChanged(ref _summary, value);
    }

    public PlayListFileItem SelectedPlaylist
    {
        get => _selectedPlaylist;
        set => this.RaiseAndSetIfChanged(ref _selectedPlaylist, value);
    }

    public int? SelectedPlaylistIndex
    {
        get => _selectedPlaylistIndex;
        set => this.RaiseAndSetIfChanged(ref _selectedPlaylistIndex, value);
    }

    public TimeSpan ElapsedTime
    {
        get => _elapsedTime;
        set => this.RaiseAndSetIfChanged(ref _elapsedTime, value);
    }

    public TimeSpan RemainingTime
    {
        get => _remainingTime;
        set => this.RaiseAndSetIfChanged(ref _remainingTime, value);
    }

    public bool IsScanRunning
    {
        get => _isScanRunning;
        set => this.RaiseAndSetIfChanged(ref _isScanRunning, value);
    }

    public double? ScanProgress
    {
        get => _scanProgress;
        set => this.RaiseAndSetIfChanged(ref _scanProgress, value);
    }

    public string ProcessedFile
    {
        get => _processedFile;
        set => this.RaiseAndSetIfChanged(ref _processedFile, value);
    }

    public bool IsPopupVisible
    {
        get => _popupVisible;
        set => this.RaiseAndSetIfChanged(ref _popupVisible, value);
    }

    public bool ShowConfig
    {
        get => _showConfig;
        set
        {
            if (_showConfig == value) return;
            this.RaiseAndSetIfChanged(ref _showConfig, value);
            if (!value)
            {
                App.ApplyTheme(BDInfoSettings.Theme);
                BDInfoSettings.Save();
                BDInfoLibSettings.Save();
            }
        }
    }

    public MainWindowViewModel()
    {
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SelectedPlaylist))
                UpdatePlaylist();
        };

        OpenReportWindow = ReactiveCommand.CreateFromTask(OpenReportWindowImpl);
    }

    public MainWindowViewModel(string[] args) : this()
    {
        Folder = args.First();
        Rescan();
    }

    public async void ShowAboutAvaloniaDialog()
    {
        var aboutDialog = new Avalonia.Dialogs.AboutAvaloniaDialog();
        await aboutDialog.ShowDialog(MainWindow.Instance);
    }

    public async void SelectFolder()
    {
        var path = await MainWindow.Instance.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions()
            {
                AllowMultiple = false,
                Title = "Select Folder"
            });

        if (!(path.Count > 0)) return;

        IsImage = false;

        var localPath = path.First().TryGetLocalPath();
        if (!string.IsNullOrEmpty(localPath))
            SetPath(localPath);
    }

    public async void SelectIso()
    {
        var path = await MainWindow.Instance.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions()
        {
            AllowMultiple = false,
            FileTypeFilter = new List<FilePickerFileType>()
            {
                new("ISO Files")
                {
                    Patterns = new List<string> { "*.iso" }
                }
            }
        });

        if (!(path.Count > 0)) return;

        IsImage = true;

        var localPath = path.First().TryGetLocalPath();
        if (!string.IsNullOrEmpty(localPath))
            SetPath(localPath);
    }

    public void Rescan()
    {
        if (string.IsNullOrEmpty(Folder)) return;

        var attr = File.GetAttributes(Folder);
        IsImage = attr.HasFlag(FileAttributes.Normal) || attr.HasFlag(FileAttributes.Archive);

        SetPath(Folder);
    }

    private void SetPath(string path)
    {
        if (IsImage)
            Folder = path;

        InitBDRom(path);
    }

    public void InitBDRom(string path)
    {
        IsPopupVisible = true;
        _scanResult = new ScanBDROMResult();
        _activeScanPlaylists = null;
        _streamFile = null;

        PlaylistFiles.Clear();
        StreamFiles.Clear();
        Streams.Clear();

        _initBDROMWorker = new BackgroundWorker();
        _initBDROMWorker.WorkerReportsProgress = true;
        _initBDROMWorker.WorkerSupportsCancellation = true;
        _initBDROMWorker.DoWork += InitBDROMWork;
        _initBDROMWorker.ProgressChanged += InitBDROMProgress;
        _initBDROMWorker.RunWorkerCompleted += InitBDROMCompleted;
        _initBDROMWorker.RunWorkerAsync(path);
    }

    internal void LoadFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            throw new DirectoryNotFoundException($"Blu-ray folder not found: '{folderPath}'.");
        }

        IsImage = false;
        LoadSourceSynchronously(folderPath);
    }

    internal void LoadIso(string isoPath)
    {
        if (string.IsNullOrWhiteSpace(isoPath) || !File.Exists(isoPath))
        {
            throw new FileNotFoundException($"Blu-ray ISO image not found: '{isoPath}'.", isoPath);
        }

        IsImage = true;
        Folder = isoPath;
        LoadSourceSynchronously(isoPath);
    }

    private void LoadSourceSynchronously(string path)
    {
        _scanResult = new ScanBDROMResult();
        _activeScanPlaylists = null;
        _streamFile = null;
        PlaylistFiles.Clear();
        StreamFiles.Clear();
        Streams.Clear();

        _bdRom?.Dispose();
        _bdRom = new BDROM(path);
        _bdRom.Scan();

        PopulateDiscSummaryAndPlaylists();
    }

    private void InitBDROMWork(object sender, DoWorkEventArgs e)
    {
        try
        {
            _activeScanPlaylists = null;
            _streamFile = null;
            _bdRom?.Dispose();
            _bdRom = new BDROM((string)e.Argument);
            _bdRom.PlaylistFileScanError += BdRomPlaylistFileScanError;
            _bdRom.StreamFileScanError += BdRomStreamFileScanError;
            _bdRom.StreamClipFileScanError += BdRomStreamClipFileScanError;
            _bdRom.Scan();
            e.Result = null;
        }
        catch (Exception ex)
        {
            e.Result = ex;
        }
    }

    private static bool ShowScanErrorPrompt(string text)
    {
        async Task<ButtonResult> ShowAsync() =>
            await MessageBoxManager.GetMessageBoxStandard(
                    title: "BDInfo Scan Error",
                    text: text,
                    @enum: ButtonEnum.YesNo,
                    icon: Icon.Error,
                    windowStartupLocation: WindowStartupLocation.CenterOwner)
                .ShowWindowDialogAsync(MainWindow.Instance);

        var result = Dispatcher.UIThread.CheckAccess()
            ? ShowAsync().GetAwaiter().GetResult()
            : Dispatcher.UIThread.InvokeAsync(ShowAsync).GetAwaiter().GetResult();

        return result == ButtonResult.Yes;
    }

    private bool BdRomPlaylistFileScanError(TSPlaylistFile playlistFile, Exception ex)
    {
        return ShowScanErrorPrompt(
            $"An error occurred while scanning the playlist file {playlistFile.Name}.\r\n" +
            "The disc may be copy-protected or damaged.\r\n" +
            "Do you want to continue scanning the playlist files?");
    }

    private bool BdRomStreamFileScanError(TSStreamFile streamFile, Exception ex)
    {
        return ShowScanErrorPrompt(
            $"An error occurred while scanning the stream file {streamFile.Name}.\r\n" +
            "The disc may be copy-protected or damaged.\r\n" +
            "Do you want to continue scanning the stream files?");
    }

    private bool BdRomStreamClipFileScanError(TSStreamClipFile streamClipFile, Exception ex)
    {
        return ShowScanErrorPrompt(
            $"An error occurred while scanning the stream clip file {streamClipFile.Name}.\r\n" +
            "The disc may be copy-protected or damaged.\r\n" +
            "Do you want to continue scanning the stream clip files?");
    }

    private void InitBDROMProgress(object sender, ProgressChangedEventArgs e)
    {
        // ignored
    }

    private async void InitBDROMCompleted(object sender, RunWorkerCompletedEventArgs e)
    {
        IsPopupVisible = false;

        if (e.Result != null)
        {

            var msg = $"{((Exception)e.Result).Message}";
            await MessageBoxManager.GetMessageBoxStandard(
                    title: "BDInfo Error",
                    text: msg,
                    @enum: ButtonEnum.Ok,
                    icon: Icon.Error,
                    windowStartupLocation: WindowStartupLocation.CenterOwner)
                .ShowWindowDialogAsync(MainWindow.Instance);
            return;
        }

        PopulateDiscSummaryAndPlaylists();
    }

    private void PopulateDiscSummaryAndPlaylists()
    {
        DiscSummary = string.Empty;

        if (!string.IsNullOrEmpty(_bdRom.DiscTitle))
        {
            DiscSummary += $"Disc Title: {_bdRom.DiscTitle}\r\n";
        }

        if (!IsImage)
            Folder = _bdRom.DirectoryRoot?.FullName;

        if (_bdRom.DirectoryBDMV != null)
        {
            DiscSummary += $"Detected BDMV Folder: {_bdRom.DirectoryBDMV.FullName} (Disc Label: {_bdRom.VolumeLabel})\r\n";
            if (IsImage)
                DiscSummary += $"ISO Image: {Folder}\r\n";
        }

        var features = new List<string>();
        if (_bdRom.IsUHD)
        {
            features.Add("Ultra HD");
        }
        if (_bdRom.Is50Hz)
        {
            features.Add("50Hz Content");
        }
        if (_bdRom.IsBDPlus)
        {
            features.Add("BD+ Copy Protection");
        }
        if (_bdRom.IsBDJava)
        {
            features.Add("BD-Java");
        }
        if (_bdRom.Is3D)
        {
            features.Add("Blu-ray 3D");
        }
        if (_bdRom.IsDBOX)
        {
            features.Add("D-BOX Motion Code");
        }
        if (_bdRom.IsPSP)
        {
            features.Add("PSP Digital Copy");
        }
        if (features.Count > 0)
        {
            DiscSummary += $"Detected Features: {string.Join(", ", features.ToArray())}\r\n";
        }

        DiscSummary += $"Disc Size: {_bdRom.Size:N0} bytes ({ToolBox.FormatFileSize(_bdRom.Size, true)})\r\n";

        LoadPlaylists();
    }

    public void LoadPlaylists()
    {
        if (_bdRom == null) return;

        var hasHiddenTracks = false;

        //Dictionary<string, int> playlistGroup = new Dictionary<string, int>();
        var groups = new List<List<TSPlaylistFile>>();

        var sortedPlaylistFiles = new TSPlaylistFile[_bdRom.PlaylistFiles.Count];
        _bdRom.PlaylistFiles.Values.CopyTo(sortedPlaylistFiles, 0);
        Array.Sort(sortedPlaylistFiles, ToolBox.ComparePlaylistFiles);

        foreach (var playlist in sortedPlaylistFiles)
        {
            if (!playlist.IsValid) continue;

            var matchingGroupIndex = 0;
            for (var groupIndex = 0; groupIndex < groups.Count; groupIndex++)
            {
                var group = groups[groupIndex];
                foreach (var playlist2 in group.Where(playlist2 => playlist2.IsValid))
                {
                    foreach (var clip1 in playlist.StreamClips)
                    {
                        if (playlist2.StreamClips.Any(clip2 => clip1?.Name == clip2?.Name))
                        {
                            matchingGroupIndex = groupIndex + 1;
                        }

                        if (matchingGroupIndex > 0) break;
                    }
                    if (matchingGroupIndex > 0) break;
                }
                if (matchingGroupIndex > 0) break;
            }
            if (matchingGroupIndex > 0)
            {
                groups[matchingGroupIndex - 1].Add(playlist);
            }
            else
            {
                groups.Add(new List<TSPlaylistFile> { playlist });
                //matchingGroupIndex = groups.Count;
            }
            //playlistGroup[playlist1.Name] = matchingGroupIndex;
        }

        for (var groupIndex = 0; groupIndex < groups.Count; groupIndex++)
        {
            var group = groups[groupIndex];
            group.Sort(ToolBox.ComparePlaylistFiles);

            foreach (var playlist in group.Where(playlist => playlist.IsValid))
            {
                if (playlist.HasHiddenTracks)
                {
                    hasHiddenTracks = true;
                }
                var playListFile = new PlayListFileItem
                {
                    Group = groupIndex + 1,
                    PlayListName = playlist.Name,
                    Length = new TimeSpan((long)(playlist.TotalLength * 10000000)),
                    Chapters = playlist.Chapters is { Count: > 1 } ? playlist.Chapters.Count : 0,
                    EstimatedSize = playlist.EstimatedSize,
                    TotalSize = playlist.TotalAngleSize
                };

                PlaylistFiles.Add(playListFile);
            }
        }

        if (hasHiddenTracks)
        {
            DiscSummary += "(*) Some playlists on this disc have hidden tracks. These tracks are marked with an asterisk.";
        }

        if (PlaylistFiles.Count > 0)
        {
            SelectedPlaylistIndex = 0;
        }
    }

    private void UpdatePlaylist()
    {
        StreamFiles.Clear();
        Streams.Clear();

        if (_bdRom == null || _selectedPlaylist == null) return;

        TSPlaylistFile playlistFile = null;
        var playlistFileName = _selectedPlaylist.PlayListName;
        if (_bdRom.PlaylistFiles.ContainsKey(playlistFileName))
        {
            playlistFile = _bdRom.PlaylistFiles[playlistFileName];
        }
        if (playlistFile == null) { return; }

        var clipCount = 0;
        foreach (var clip in playlistFile.GetFileDisplayStreamClips())
        {
            var effectiveAngle = clip.IsDependentViewClip
                ? clip.PairedMainClip?.AngleIndex ?? 0
                : clip.AngleIndex;
            if (effectiveAngle == 0 && (!clip.IsDependentViewClip || clipCount == 0))
            {
                ++clipCount;
            }

            var streamClip = new StreamClipItem
            {
                Index = clipCount,
                ClipName = clip.Name,
                Angle = effectiveAngle,
                Length = new TimeSpan((long)(clip.Length * 10000000)),
                TotalSize = clip.PacketSize,
                EstimatedSize = clip.GetEstimatedSize(BDInfoLibSettings.EnableSSIF)
            };
            StreamFiles.Add(streamClip);
        }

        foreach (var stream in playlistFile.SortedStreams)
        {
            var streamItem = new StreamFileItem
            {
                Codec = $"{(stream.IsHidden ? "* " : "")}{stream.CodecName}",
                Language = stream.LanguageName,
                BitRate = stream.AngleIndex > 0 ? stream.ActiveBitRate / 1000 : stream.BitRate / 1000,
                Description = stream.Description,
                PID = stream.PID
            };
            Streams.Add(streamItem);
        }
    }

    public void SelectAllPlaylists()
    {
        foreach (var item in PlaylistFiles)
        {
            item.IsChecked = true;
        }
    }

    public void UnselectPlaylists()
    {
        foreach (var item in PlaylistFiles)
        {
            item.IsChecked = false;
        }
    }

    public void StartScan()
    {
        if (_bdRom == null) return;

        if (_scanBDROMWorker is { IsBusy: true })
        {
            _abortScan = true;
            if (_streamFile != null)
                _streamFile.AbortScan = true;
            return;
        }

        ScanProgress = 0;

        var scanPlan = CollectFullScanPlan();
        _activeScanPlaylists = scanPlan.TargetPlaylistSet;

        _abortScan = false;
        _scanBDROMWorker = new BackgroundWorker();
        _scanBDROMWorker.WorkerReportsProgress = true;
        _scanBDROMWorker.WorkerSupportsCancellation = true;
        _scanBDROMWorker.DoWork += ScanBDROMWork;
        _scanBDROMWorker.ProgressChanged += ScanBDROMProgress;
        _scanBDROMWorker.RunWorkerCompleted += ScanBDROMCompleted;
        _scanBDROMWorker.RunWorkerAsync(scanPlan);
    }

    internal void RunFullScan()
    {
        if (_bdRom == null)
        {
            throw new InvalidOperationException("BDROM has not been initialized.");
        }

        _abortScan = false;
        var scanPlan = CollectFullScanPlan();
        _activeScanPlaylists = scanPlan.TargetPlaylistSet;
        try
        {
            ExecuteFullScanCore(scanPlan, useProgressTimer: false);
            UpdateSubtitleChapterCount(scanPlan.TargetPlaylists);
            UpdatePlaylistBitrates(scanPlan.TargetPlaylistSet);
        }
        finally
        {
            _activeScanPlaylists = null;
        }

        if (_scanResult.ScanException != null)
        {
            throw new InvalidOperationException(
                $"Full BDROM scan failed: {_scanResult.ScanException.Message}",
                _scanResult.ScanException);
        }

        if (_scanResult.FileExceptions.Count > 0)
        {
            var first = _scanResult.FileExceptions.First();
            throw new InvalidOperationException(
                $"Full BDROM scan encountered file error in '{first.Key}': {first.Value.Message}",
                first.Value);
        }
    }

    private sealed record FullScanPlan(
        List<TSStreamFile> StreamFiles,
        List<TSPlaylistFile> TargetPlaylists,
        HashSet<TSPlaylistFile> TargetPlaylistSet);

    private FullScanPlan CollectFullScanPlan()
    {
        var streamFiles = new List<TSStreamFile>();
        var targetPlaylists = new List<TSPlaylistFile>();
        var targetPlaylistSet = new HashSet<TSPlaylistFile>(ReferenceEqualityComparer.Instance);
        if (_bdRom == null)
        {
            return new FullScanPlan(streamFiles, targetPlaylists, targetPlaylistSet);
        }

        var checkedItems = PlaylistFiles.Where(item => item.IsChecked).ToList();
        if (checkedItems.Count == 0)
        {
            streamFiles.AddRange(_bdRom.StreamFiles.Values.Where(streamFile => streamFile != null));
            foreach (var playList in _bdRom.PlaylistFiles.Values)
            {
                if (playList != null && targetPlaylistSet.Add(playList))
                {
                    targetPlaylists.Add(playList);
                }
            }
        }
        else
        {
            var seenFiles = new HashSet<TSStreamFile>(ReferenceEqualityComparer.Instance);
            foreach (var playListFile in checkedItems)
            {
                var playListName = playListFile.PlayListName;
                if (playListName == null ||
                    !_bdRom.PlaylistFiles.TryGetValue(playListName, out var playList) ||
                    playList == null)
                {
                    continue;
                }

                if (targetPlaylistSet.Add(playList))
                {
                    targetPlaylists.Add(playList);
                }

                foreach (var clip in playList.StreamClips.Concat(playList.GetActiveDependentStreamClips()))
                {
                    if (clip?.StreamFile != null && seenFiles.Add(clip.StreamFile))
                    {
                        streamFiles.Add(clip.StreamFile);
                    }
                }
            }
        }

        return new FullScanPlan(streamFiles, targetPlaylists, targetPlaylistSet);
    }

    private void ScanBDROMWork(object sender, DoWorkEventArgs e)
    {
        ExecuteFullScanCore((FullScanPlan)e.Argument, useProgressTimer: true);
    }

    private void ExecuteFullScanCore(FullScanPlan scanPlan, bool useProgressTimer)
    {
        _scanResult = new ScanBDROMResult { ScanException = new Exception("Scan is still running.") };
        Timer timer = null;

        try
        {
            var streamFiles = scanPlan.StreamFiles;
            var targetPlaylists = scanPlan.TargetPlaylists;
            var targetPlaylistSet = scanPlan.TargetPlaylistSet;
            var scanState = new ScanBDROMState();

            var sharedWithPreservedPlaylists = new HashSet<TSStreamFile>(ReferenceEqualityComparer.Instance);
            if (_bdRom?.PlaylistFiles?.Values != null)
            {
                foreach (var playlist in _bdRom.PlaylistFiles.Values)
                {
                    if (playlist == null || targetPlaylistSet.Contains(playlist))
                        continue;

                    foreach (var clip in playlist.StreamClips.Concat(playlist.GetActiveDependentStreamClips()))
                    {
                        if (clip?.StreamFile != null)
                        {
                            sharedWithPreservedPlaylists.Add(clip.StreamFile);
                        }
                    }
                }
            }

            foreach (var playlist in targetPlaylists)
            {
                playlist.ClearBitrates(includeStreamFiles: false);
                playlist.ResetFullScanMetadata();
            }

            foreach (var streamFile in streamFiles)
            {
                if (streamFile == null)
                    continue;

                if (!sharedWithPreservedPlaylists.Contains(streamFile))
                {
                    foreach (var stream in streamFile.Streams.Values)
                    {
                        stream.PayloadBytes = 0;
                        stream.PacketCount = 0;
                        stream.PacketSeconds = 0;
                    }

                    streamFile.StreamDiagnostics.Clear();
                }

                var streamFileName = streamFile.Name;
                if (streamFileName == null) continue;

                if (BDInfoLibSettings.EnableSSIF && streamFile.InterleavedFile is { FileInfo: { } })
                {
                    scanState.TotalBytes += streamFile.InterleavedFile.FileInfo.Length;
                }
                else
                {
                    if (streamFile.FileInfo != null)
                        scanState.TotalBytes += streamFile.FileInfo.Length;
                }

                if (!scanState.PlaylistMap.ContainsKey(streamFileName))
                {
                    scanState.PlaylistMap[streamFileName] = new List<TSPlaylistFile>();
                }

                foreach (var playlist in targetPlaylists)
                {
                    if ((playlist.StreamClips.Any(clip => clip.Name == streamFileName) ||
                         playlist.HasActiveDependentStreamFile(streamFileName)) &&
                        !scanState.PlaylistMap[streamFileName].Contains(playlist))
                    {
                        scanState.PlaylistMap[streamFileName].Add(playlist);
                    }
                }
            }

            if (useProgressTimer)
            {
                timer = new Timer(ScanBDROMEvent, scanState, 500, 100);
            }

            foreach (var streamFile in streamFiles)
            {
                scanState.StreamFile = streamFile;
                scanState.Exception = null;

                var thread = new Thread(ScanBDROMThread);
                thread.Start(scanState);
                thread.Join();

                if (streamFile.FileInfo != null)
                    scanState.FinishedBytes += streamFile.FileInfo.Length;
                if (scanState.Exception != null)
                {
                    _scanResult.FileExceptions[streamFile.Name] = scanState.Exception;
                }

                if (_abortScan)
                {
                    _scanResult.ScanException = new Exception("Scan was cancelled.");
                    return;
                }
            }
            _scanResult.ScanException = null;
        }
        catch (Exception ex)
        {
            _scanResult.ScanException = ex;
        }
        finally
        {
            timer?.Dispose();
        }
    }

    private void ScanBDROMThread(object parameter)
    {
        var scanState = (ScanBDROMState)parameter;
        try
        {
            _streamFile = scanState.StreamFile;
            _streamFile.AbortScan = false;
            var playlists = scanState.PlaylistMap[_streamFile.Name];
            _streamFile.Scan(playlists, true);
        }
        catch (Exception ex)
        {
            scanState.Exception = ex;
        }
        finally
        {
            _streamFile = null;
        }
    }

    private void ScanBDROMEvent(object state)
    {
        try
        {
            if (_scanBDROMWorker is { IsBusy: true, CancellationPending: false })
            {
                _scanBDROMWorker.ReportProgress(0, state);
            }
        }
        catch (Exception)
        {
            // ignored
        }
    }

    private void ScanBDROMProgress(object sender, ProgressChangedEventArgs e)
    {
        var scanState = (ScanBDROMState)e.UserState;

        try
        {
            if (scanState is { StreamFile: { } })
            {
                ProcessedFile = $"Scanning {scanState.StreamFile.DisplayName}...";
            }

            if (scanState != null)
            {
                var finishedBytes = scanState.FinishedBytes;
                if (scanState.StreamFile != null)
                {
                    finishedBytes += scanState.StreamFile.Size;
                }

                var progress = ((double)finishedBytes / scanState.TotalBytes);
                if (progress < 0) progress = 0;
                if (progress > 1) progress = 1;
                ScanProgress = progress * 100;

                ElapsedTime = DateTime.Now.Subtract(scanState.TimeStarted);
                RemainingTime = progress is > 0 and < 100 
                    ? new TimeSpan((long)(ElapsedTime.Ticks / progress) - ElapsedTime.Ticks) 
                    : new TimeSpan(0);
            }

            UpdateSubtitleChapterCount(_activeScanPlaylists);
            UpdatePlaylistBitrates(_activeScanPlaylists);
        }
        catch (Exception)
        {
            // ignored
        }
    }

    private async void ScanBDROMCompleted(object sender, RunWorkerCompletedEventArgs e)
    {
        IsScanRunning = false;

        var completedPlaylists = _activeScanPlaylists;
        _activeScanPlaylists = null;

        UpdateSubtitleChapterCount(completedPlaylists);
        UpdatePlaylistBitrates(completedPlaylists);

        ScanProgress = 100;
        ProcessedFile = "Scan complete";

        ElapsedTime = TimeSpan.Zero;
        RemainingTime = TimeSpan.Zero;

        if (_scanResult.ScanException != null)
        {
            var msg = $"{_scanResult.ScanException.Message}";
            await MessageBoxManager
                .GetMessageBoxStandard("BDInfo Error", msg,
                    ButtonEnum.Ok, Icon.Error,
                    windowStartupLocation: WindowStartupLocation.CenterOwner)
                .ShowWindowDialogAsync(MainWindow.Instance);
        }
        else
        {
            if (BDInfoSettings.AutosaveReport)
            {
                await OpenReportWindowImpl();
            }
            else if (_scanResult.FileExceptions.Count > 0)
            {
                await MessageBoxManager
                    .GetMessageBoxStandard("BDInfo Scan", "Scan completed with errors (see report).",
                        ButtonEnum.Ok, Icon.Warning,
                        windowStartupLocation: WindowStartupLocation.CenterOwner)
                    .ShowWindowDialogAsync(MainWindow.Instance);
            }
            else
            {
                await MessageBoxManager
                    .GetMessageBoxStandard("BDInfo Scan", "Scan completed successfully.",
                        ButtonEnum.Ok, Icon.Info,
                        windowStartupLocation: WindowStartupLocation.CenterOwner)
                    .ShowWindowDialogAsync(MainWindow.Instance);
            }
        }

    }

    private void UpdateSubtitleChapterCount(IReadOnlyCollection<TSPlaylistFile> targetPlaylists)
    {
        if (_bdRom == null || targetPlaylists == null) return;

        foreach (var playlist in targetPlaylists)
        {
            if (playlist == null) continue;

            foreach (var stream in playlist.Streams.Values.Where(stream => stream is { IsGraphicsStream: true }))
            {
                ((TSGraphicsStream)stream).ForcedCaptions = 0;
                ((TSGraphicsStream)stream).Captions = 0;
            }

            foreach (var clip in playlist.StreamClips)
            {
                if (clip?.StreamFile?.Streams.Values == null) continue;

                foreach (var stream in clip.StreamFile.Streams.Values.Where(stream => stream is { IsGraphicsStream: true }))
                {
                    if (!playlist.Streams.ContainsKey(stream.PID)) continue;

                    var plStream = (TSGraphicsStream)playlist.Streams[stream.PID];
                    var clipStream = (TSGraphicsStream)stream;

                    plStream.ForcedCaptions += clipStream.ForcedCaptions;
                    plStream.Captions += clipStream.Captions;

                    if (plStream.Width == 0 && clipStream.Width > 0)
                        plStream.Width = clipStream.Width;
                    if (plStream.Height == 0 && clipStream.Height > 0)
                        plStream.Height = clipStream.Height;
                }
            }
        }
    }

    private void UpdatePlaylistBitrates(IReadOnlySet<TSPlaylistFile> targetPlaylists)
    {
        if (_bdRom == null) return;

        foreach (var item in PlaylistFiles)
        {
            var playlistName = item.PlayListName;
            if (playlistName == null ||
                !_bdRom.PlaylistFiles.TryGetValue(playlistName, out var playlist) ||
                (targetPlaylists != null && !targetPlaylists.Contains(playlist)))
            {
                continue;
            }

            item.TotalSize = playlist.TotalAngleSize;
        }

        if (SelectedPlaylist == null)
        {
            return;
        }

        var selectedPlaylistName = SelectedPlaylist.PlayListName;
        if (selectedPlaylistName == null ||
            !_bdRom.PlaylistFiles.TryGetValue(selectedPlaylistName, out var selectedPlaylistFile) ||
            selectedPlaylistFile == null ||
            (targetPlaylists != null && !targetPlaylists.Contains(selectedPlaylistFile)))
        {
            return;
        }

        var displayClips = selectedPlaylistFile.GetFileDisplayStreamClips();
        for (var i = 0; i < StreamFiles.Count; i++)
        {
            var file = StreamFiles[i];

            if (displayClips.Count <= i ||
                displayClips[i]?.Name != file.ClipName) continue;
            file.TotalSize = displayClips[i].PacketSize;
        }

        for (var i = 0; i < Streams.Count; i++)
        {
            var streamItem = Streams[i];
            if (i >= selectedPlaylistFile.SortedStreams.Count ||
                selectedPlaylistFile.SortedStreams[i].PID != streamItem.PID) continue;

            var stream = selectedPlaylistFile.SortedStreams[i];

            streamItem.BitRate = stream switch
            {
                { AngleIndex: > 0 } => (int)Math.Round((double)stream.ActiveBitRate / 1000),
                { AngleIndex: <= 0 } => (int)Math.Round((double)stream.BitRate / 1000),
                _ => 0
            };
            streamItem.Description = stream?.Description;
        }
    }

    internal List<TSPlaylistFile> GetReportPlaylists()
    {
        List<TSPlaylistFile> playlists = new();
        if (_bdRom == null)
        {
            return playlists;
        }

        var source = PlaylistFiles.Any(item => item.IsChecked)
            ? PlaylistFiles.Where(item => item.IsChecked)
            : PlaylistFiles;

        foreach (var item in source)
        {
            if (_bdRom.PlaylistFiles.TryGetValue(item.PlayListName, out var value))
                playlists.Add(value);
        }

        return playlists;
    }

    internal ReportWindowViewModel CreateReportViewModel() =>
        new(_bdRom, GetReportPlaylists(), _scanResult);

    private async Task OpenReportWindowImpl()
    {
        var playlists = GetReportPlaylists();

        var reportWindow = new ReportWindow(MainWindow.Instance.Position)
        {
            DataContext = new ReportWindowViewModel(_bdRom, playlists, _scanResult)
        };

        await reportWindow.ShowDialog(MainWindow.Instance);
    }

    public void Dispose()
    {
        _activeScanPlaylists = null;
        _streamFile = null;
        _scanBDROMWorker = null;
        _initBDROMWorker = null;
        _bdRom?.Dispose();
        _bdRom = null;
        GC.SuppressFinalize(this);
    }
}
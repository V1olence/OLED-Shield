using System.IO;
using System.Windows.Threading;
using OledShield.Abstractions;
using OledShield.Infrastructure;
using OledShield.Models;
using OledShield.Rendering;
using OledShield.Tests.TestHelpers;
using OledShield.UI;
using OledShield.UI.ViewModels;
using Xunit;

namespace OledShield.Tests;

public sealed class SettingsViewModelComponentsTests : IDisposable {
  private readonly string _tempDir = Path.Combine(
      Path.GetTempPath(),
      "OledShieldVmTests_" + Guid.NewGuid().ToString("N"));

  public void Dispose() {
    if (Directory.Exists(_tempDir)) {
      try {
        Directory.Delete(_tempDir, recursive: true);
      } catch {
        // Best effort cleanup.
      }
    }
  }

  private sealed class FakeUiPlatformService : IUiPlatformService {
    public string[]? NextMaskFiles { get; set; }
    public string? NextBackgroundFile { get; set; }
    public string? NextStorageDir { get; set; }
    public Exception? ThrowOnImport { get; set; }
    public string? LastOpenedFolder { get; private set; }
    public int RestartCount { get; private set; }

    public string[]? PickMaskPngFiles(string profileName, string initialDirectory) {
      if (ThrowOnImport is not null) {
        throw ThrowOnImport;
      }

      return NextMaskFiles;
    }

    public string? PickPreviewBackgroundImage(string? initialDirectory) => NextBackgroundFile;

    public string? ShowStorageLocationDialog(StorageLocationResolver resolver) => NextStorageDir;

    public void OpenFolderInExplorer(string directoryPath) => LastOpenedFolder = directoryPath;

    public void RestartApplication() => RestartCount++;
  }

  [Fact]
  public void EditHistoryManager_EnforcesBoundsBatchingSelectionAndMidBatchGuard() {
    var history = new EditHistoryManager();
    Guid layerAId = Guid.NewGuid();
    Guid layerBId = Guid.NewGuid();
    var profile = new DimmingProfile {
      GlobalDimmingStrength = 0.50,
      Layers = [
        new MaskRegionLayer { Id = layerAId, Name = "A" },
        new MaskRegionLayer { Id = layerBId, Name = "B" }
      ]
    };

    history.Reset(profile, layerAId);
    Assert.False(history.CanUndo);
    Assert.False(history.CanRedo);

    // 25 steps should cap undo stack at 20
    for (int i = 1; i <= 25; i++) {
      profile.GlobalDimmingStrength = i / 100.0;
      history.CommitIfChanged(profile, layerAId);
    }
    Assert.Equal(EditHistoryManager.MaxHistory, history.UndoCount);
    Assert.True(history.CanUndo);

    // Mid-batch Undo/Redo must be rejected without corrupting batch depth
    history.BeginBatch();
    Assert.True(history.IsInBatch);
    Assert.False(history.CanUndo);
    Assert.False(history.TryUndo(profile, layerAId, out _));
    profile.GlobalDimmingStrength = 0.90;
    history.EndBatch(profile, layerAId);
    Assert.False(history.IsInBatch);

    // Selection update before deleting layer B must restore layerBId on Undo
    history.UpdateCurrentSelection(layerBId);
    profile.Layers.RemoveAll(l => l.Id == layerBId);
    history.CommitIfChanged(profile, layerAId);

    Assert.True(history.TryUndo(profile, layerAId, out EditHistoryManager.Snapshot? restored));
    Assert.NotNull(restored);
    Assert.Equal(layerBId, restored.SelectedLayerId);
    Assert.Equal(2, restored.Profile.Layers.Count);
  }

  [Fact]
  public void GlobalProfileValuesViewModel_ClampedOutOfRangeInputRaisesPropertyChangedAndLinksDelays() {
    var profile = new DimmingProfile {
      GlobalDimmingStrength = 1.0,
      GlobalFeatherSizePx = 0,
      LinkHoverDelays = true,
      HoverFadeOutDelayMs = 150,
      HoverFadeInDelayMs = 150
    };
    int workspaceModCount = 0;
    int inheritedCount = 0;

    var vm = new GlobalProfileValuesViewModel(
        () => profile,
        () => profile,
        () => inheritedCount++,
        () => workspaceModCount++);

    var raisedProps = new List<string?>();
    vm.PropertyChanged += (_, e) => raisedProps.Add(e.PropertyName);

    // Setting 500 when already at 100 must still raise PropertyChanged so WPF TextBox resyncs
    vm.EditGlobalDimmingPercent = 500;
    Assert.Contains(nameof(GlobalProfileValuesViewModel.EditGlobalDimmingPercent), raisedProps);
    Assert.Equal(1.0, profile.GlobalDimmingStrength);
    Assert.Equal(0, workspaceModCount);

    // Linked hover delays update both Out and In
    vm.EditHoverFadeOutDelayMs = 300;
    Assert.Equal(300, profile.HoverFadeOutDelayMs);
    Assert.Equal(300, profile.HoverFadeInDelayMs);
    Assert.Equal(1, workspaceModCount);

    // Unlink and verify independent change
    vm.EditLinkHoverDelays = false;
    vm.EditHoverFadeInDelayMs = 450;
    Assert.Equal(300, profile.HoverFadeOutDelayMs);
    Assert.Equal(450, profile.HoverFadeInDelayMs);
  }

  [Fact]
  public void ProfileManagementViewModel_RejectsSwitchInEditModeAndRollsBackSelection() {
    Directory.CreateDirectory(_tempDir);
    var configStore = new JsonConfigStore(_tempDir);
    AppConfig cfg = configStore.Load();
    var repo = new FolderProfileRepository(configStore, cfg);
    repo.CreateProfile("Gaming", copyFromActive: false);
    repo.SetActiveProfile("Default");

    bool inEditMode = true;
    string? feedback = null;
    var platform = new FakeUiPlatformService();
    var vm = new ProfileManagementViewModel(repo, platform, () => inEditMode, msg => feedback = msg);
    vm.RefreshFromRepository();

    Assert.Equal("Default", vm.SelectedProfileName);

    var changedProps = new List<string?>();
    vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

    // Attempt switch while in edit mode -> must revert to Default
    vm.SelectedProfileName = "Gaming";
    Assert.Equal("Default", vm.SelectedProfileName);
    Assert.Equal("Default", repo.GetActive().Name);
    Assert.Equal(2, changedProps.Count(p => p == nameof(ProfileManagementViewModel.SelectedProfileName)));

    // Open folder delegates to IUiPlatformService
    vm.OpenProfileFolderCommand.Execute(null);
    Assert.Equal(repo.GetProfileDirectory("Default"), platform.LastOpenedFolder);
    Assert.Null(feedback);
  }

  [Fact]
  public void AboutViewModel_LoadsVersionAndLicensesLazily() {
    var about = new AboutViewModel();
    Assert.StartsWith("Version ", about.AppVersionText);
    Assert.False(about.IsAboutPopupOpen);
    Assert.False(about.IsThirdPartyLicensesPopupOpen);

    about.OpenAboutPopupCommand.Execute(null);
    Assert.True(about.IsAboutPopupOpen);
    about.OpenThirdPartyLicensesPopupCommand.Execute(null);
    Assert.True(about.IsThirdPartyLicensesPopupOpen);
    Assert.False(string.IsNullOrWhiteSpace(about.ThirdPartyLicensesText));
  }

  [Fact]
  public void EditorAndShellViewModel_FixRemoveLayerLeakDuplicateGuidExternalSwitchAndDisplayChange() {
    StaTestRunner.Run(() => {
      Directory.CreateDirectory(_tempDir);
      var configStore = new JsonConfigStore(_tempDir);
      AppConfig cfg = configStore.Load();
      cfg.IsOverlayEnabled = false;
      cfg.ToggleOverlayHotkey = HotkeyBinding.Empty;
      configStore.Save(cfg);

      var repo = new FolderProfileRepository(configStore, cfg);
      var monitorService = new MultiResolutionMonitorServiceStub();

      using var maskSource = new WicMaskSource();
      using var overlayWin = new Win32OverlayWindow(monitorService.ResolveTargetMonitor(string.Empty));
      using var renderer = new DCompOverlayRenderer();
      using var hotkeyService = new GlobalHotkeyService();
      using var engine = new OverlayEngine(
          Dispatcher.CurrentDispatcher,
          monitorService,
          maskSource,
          repo,
          overlayWin,
          renderer,
          hotkeyService);
      engine.Initialize();

      var platform = new FakeUiPlatformService();
      var vm = new SettingsViewModel(engine, monitorService, maskSource, configStore, platform);

      // 1. Storage folder revert resets IsStorageRestartRequired
      string otherDir = Path.Combine(Path.GetTempPath(), "OledShieldVmTests_Other_" + Guid.NewGuid().ToString("N"));
      try {
        platform.NextStorageDir = otherDir;
        vm.AppSettings.ChangeStorageFolderCommand.Execute(null);
        Assert.True(vm.AppSettings.IsStorageRestartRequired);

        platform.NextStorageDir = _tempDir;
        vm.AppSettings.ChangeStorageFolderCommand.Execute(null);
        Assert.False(vm.AppSettings.IsStorageRestartRequired);
      } finally {
        if (Directory.Exists(otherDir)) {
          try { Directory.Delete(otherDir, recursive: true); } catch { /* Best effort */ }
        }
      }

      // 2. File import error sets feedback without throwing
      vm.EnterEditModeCommand.Execute(null);
      platform.ThrowOnImport = new IOException("Simulated disk error");
      vm.Editor.AddLayerFromFileCommand.Execute(null);
      Assert.Contains("Simulated disk error", vm.FeedbackMessage);
      platform.ThrowOnImport = null;

      // 3. Add two shape layers and test RemoveLayer updates ToggleAllLayerCardsLabel & CanExecute
      vm.Editor.AddShapeLayer(GeometricShapeKind.Rectangle);
      Assert.Single(vm.Editor.EditLayers);
      vm.Editor.EditLayers[0].IsSettingsExpanded = true;
      Assert.Equal("▴ Collapse All", vm.Editor.ToggleAllLayerCardsLabel);
      Assert.True(vm.Editor.ToggleAllLayerCardsCommand.CanExecute(null));

      LayerItemViewModel addedLayer = vm.Editor.EditLayers[0];
      vm.Editor.RemoveLayer(addedLayer);
      Assert.Empty(vm.Editor.EditLayers);
      Assert.Equal("▾ Expand All", vm.Editor.ToggleAllLayerCardsLabel);
      Assert.False(vm.Editor.ToggleAllLayerCardsCommand.CanExecute(null));

      // Mutating IsSettingsExpanded on removed layer must not fire ToggleAllLayerCardsLabel
      int toggleLabelChanges = 0;
      vm.Editor.PropertyChanged += (_, e) => {
        if (e.PropertyName == nameof(OverlayEditorViewModel.ToggleAllLayerCardsLabel)) {
          toggleLabelChanges++;
        }
      };
      addedLayer.IsSettingsExpanded = false;
      Assert.Equal(0, toggleLabelChanges);

      // 4. Duplicate GUIDs in WorkingEditProfile do not crash RebuildEditLayerList
      Guid dupId = Guid.NewGuid();
      engine.WorkingEditProfile!.Layers.Add(new MaskRegionLayer { Id = dupId, Name = "Dup1" });
      engine.WorkingEditProfile!.Layers.Add(new MaskRegionLayer { Id = dupId, Name = "Dup2" });
      vm.Editor.RebuildEditLayerList(dupId);
      vm.Editor.AddShapeLayer(GeometricShapeKind.Ellipse);
      Assert.Equal(3, vm.Editor.EditLayers.Count);

      // 5. External profile switch while in edit mode closes LivePreviewWindow & clears history
      Assert.True(engine.IsEditMode, "Must be in edit mode before external switch");
      int closeRequests = 0;
      vm.RequestCloseLivePreview += (_, _) => closeRequests++;
      repo.CreateProfile("Second", copyFromActive: false);
      Assert.True(
          closeRequests >= 1,
          $"Immediate check: closeRequests={closeRequests}, isEdit={engine.IsEditMode}, active={repo.GetActive().Name}");
      Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
      Assert.Equal(0, vm.Editor.UndoHistoryCount);
    }, initializeWpfApplication: false);
  }
}

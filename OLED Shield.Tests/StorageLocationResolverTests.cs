using System.IO;
using OledShield.Infrastructure;
using Xunit;

namespace OledShield.Tests;

public sealed class StorageLocationResolverTests : IDisposable {
  private readonly string _tempRoot;
  private readonly string _appBaseDir;
  private readonly string _localAppDataDir;
  private readonly string _documentsDir;
  private string? _registryValue;

  public StorageLocationResolverTests() {
    _tempRoot = Path.Combine(Path.GetTempPath(), $"OledShield_StorageTest_{Guid.NewGuid():N}");
    _appBaseDir = Path.Combine(_tempRoot, "App");
    _localAppDataDir = Path.Combine(_tempRoot, "LocalAppData");
    _documentsDir = Path.Combine(_tempRoot, "Documents");

    Directory.CreateDirectory(_appBaseDir);
    Directory.CreateDirectory(_localAppDataDir);
    Directory.CreateDirectory(_documentsDir);
  }

  public void Dispose() {
    try { Directory.Delete(_tempRoot, recursive: true); } catch { /* Best effort */ }
  }

  private StorageLocationResolver CreateResolver() => new(
      _appBaseDir,
      _localAppDataDir,
      _documentsDir,
      () => _registryValue,
      path => _registryValue = path);

  [Fact]
  public void TryResolveConfiguredDirectory_ReturnsFalse_WhenNoPortableOrRegistryValue() {
    StorageLocationResolver resolver = CreateResolver();

    bool resolved = resolver.TryResolveConfiguredDirectory(out string? dir);

    Assert.False(resolved);
    Assert.Null(dir);
  }

  [Fact]
  public void TryResolveConfiguredDirectory_PrefersPortable_WhenPortableConfigExists() {
    StorageLocationResolver resolver = CreateResolver();
    Directory.CreateDirectory(resolver.PortablePath);
    File.WriteAllText(Path.Combine(resolver.PortablePath, "config.json"), "{}");
    _registryValue = resolver.DocumentsPath;

    bool resolved = resolver.TryResolveConfiguredDirectory(out string? dir);

    Assert.True(resolved);
    Assert.Equal(resolver.PortablePath, dir);
  }

  [Fact]
  public void TryResolveConfiguredDirectory_UsesRegistryPath_WhenWritable() {
    StorageLocationResolver resolver = CreateResolver();
    _registryValue = resolver.DocumentsPath;

    bool resolved = resolver.TryResolveConfiguredDirectory(out string? dir);

    Assert.True(resolved);
    Assert.Equal(resolver.DocumentsPath, dir);
  }

  [Fact]
  public void CommitSelection_Portable_CreatesDirectoryWithoutWritingRegistry() {
    StorageLocationResolver resolver = CreateResolver();

    string selected = resolver.CommitSelection(StorageLocationKind.Portable);

    Assert.Equal(resolver.PortablePath, selected);
    Assert.True(Directory.Exists(selected));
    Assert.Null(_registryValue);
  }

  [Fact]
  public void CommitSelection_DocumentsAndCustom_CreatesDirectoryAndWritesRegistry() {
    StorageLocationResolver resolver = CreateResolver();

    string docs = resolver.CommitSelection(StorageLocationKind.Documents);
    Assert.Equal(resolver.DocumentsPath, docs);
    Assert.True(Directory.Exists(docs));
    Assert.Equal(docs, _registryValue);

    string customTarget = Path.Combine(_tempRoot, "CustomData");
    string custom = resolver.CommitSelection(StorageLocationKind.Custom, customTarget);
    Assert.Equal(Path.GetFullPath(customTarget), custom);
    Assert.True(Directory.Exists(custom));
    Assert.Equal(custom, _registryValue);
  }

  [Fact]
  public void CommitSelection_CustomEmptyPath_Throws() {
    StorageLocationResolver resolver = CreateResolver();

    Assert.Throws<InvalidOperationException>(() =>
        resolver.CommitSelection(StorageLocationKind.Custom, "   "));
  }

  [Fact]
  public void IsDirectoryWritable_HandlesNonExistentNestedPathAndEmptyInput() {
    string nested = Path.Combine(_tempRoot, "SubA", "SubB");

    Assert.True(StorageLocationResolver.IsDirectoryWritable(nested));
    Assert.False(Directory.Exists(nested));
    Assert.False(StorageLocationResolver.IsDirectoryWritable(" "));
  }

  [Fact]
  public void MigrateStorageData_CopiesConfigAndProfiles_WhenDestinationIsEmpty() {
    StorageLocationResolver resolver = CreateResolver();
    Directory.CreateDirectory(Path.Combine(resolver.AppDataLocalPath, "Default", "Masks"));
    File.WriteAllText(Path.Combine(resolver.AppDataLocalPath, "config.json"), "{\"activeProfileName\":\"Default\"}");
    File.WriteAllText(Path.Combine(resolver.AppDataLocalPath, "Default", "profile.json"), "{}");
    File.WriteAllText(Path.Combine(resolver.AppDataLocalPath, "Default", "Masks", "hud.png"), "png");

    resolver.MigrateStorageData(resolver.AppDataLocalPath, resolver.DocumentsPath);

    Assert.True(File.Exists(Path.Combine(resolver.DocumentsPath, "config.json")));
    Assert.True(File.Exists(Path.Combine(resolver.DocumentsPath, "Default", "profile.json")));
    Assert.True(File.Exists(Path.Combine(resolver.DocumentsPath, "Default", "Masks", "hud.png")));
  }

  [Fact]
  public void MigrateStorageData_DeactivatesPortableConfig_WhenSwitchingAwayFromPortable() {
    StorageLocationResolver resolver = CreateResolver();
    Directory.CreateDirectory(resolver.PortablePath);
    File.WriteAllText(Path.Combine(resolver.PortablePath, "config.json"), "{\"portable\":true}");

    resolver.MigrateStorageData(resolver.PortablePath, resolver.DocumentsPath);

    Assert.False(File.Exists(Path.Combine(resolver.PortablePath, "config.json")));
    Assert.True(File.Exists(Path.Combine(resolver.PortablePath, "config.json.migrated.bak")));
    Assert.True(File.Exists(Path.Combine(resolver.DocumentsPath, "config.json")));
  }
}

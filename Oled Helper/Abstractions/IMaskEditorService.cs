using OledHelper.Models;

namespace OledHelper.Abstractions;

/// <summary>
/// Phase 3 Extension Point: Interactive live-screen mask editor contract.
/// Temporarily disables click-through on <see cref="IOverlayWindow"/> to draw zones, gradients, and brush strokes.
/// </summary>
public interface IMaskEditorService : IDisposable
{
    bool IsEditing { get; }

    event EventHandler<string>? MaskExported;

    void BeginEditSession(IOverlayWindow overlayWindow, DimmingProfile targetProfile);
    void CancelEditSession();
    Task<string?> CommitAndExportAsync(CancellationToken cancellationToken = default);
}

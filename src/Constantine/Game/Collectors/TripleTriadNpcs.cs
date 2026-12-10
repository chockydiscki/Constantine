using NativeUiState = FFXIVClientStructs.FFXIV.Client.Game.UI.UIState;
using TripleTriadResidentSheet = Lumina.Excel.Sheets.TripleTriadResident;

namespace Constantine.Game.Collectors;

/// <summary>
/// Whether the player has beaten a Triple Triad opponent. Dalamud's
/// IUnlockState has no such check; the game's own UIState function reads its
/// "beaten residents" bitmap (TripleTriadResident row = TripleTriad row id).
/// </summary>
internal static class TripleTriadNpcs
{
    public static unsafe bool IsBeaten(TripleTriadResidentSheet row)
    {
        NativeUiState* uiState = NativeUiState.Instance();
        return uiState != null && uiState->IsTripleTriadNpcBeaten(row.RowId);
    }
}

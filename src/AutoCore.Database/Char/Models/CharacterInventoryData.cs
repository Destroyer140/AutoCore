using System.ComponentModel.DataAnnotations.Schema;

namespace AutoCore.Database.Char.Models;

/// <summary>
/// One persisted cargo item for a character. Coids are map-local and regenerated on load, so only the
/// CBID + grid cell + quantity are stored (the item is re-instanced from its clonebase on entry). Key
/// is the surrogate <see cref="Id"/>; a character has many rows. Restored into our CargoGrid — we keep
/// our footprint-aware grid (the RE-verified winner) rather than SCAR's flat 1x1 InventoryManager.
/// </summary>
[Table("character_inventory")]
public class CharacterInventoryData
{
    public long Id { get; set; }
    public long CharacterCoid { get; set; }
    public int Cbid { get; set; }
    public int Col { get; set; }
    public int Row { get; set; }
    public int Quantity { get; set; } = 1;
}

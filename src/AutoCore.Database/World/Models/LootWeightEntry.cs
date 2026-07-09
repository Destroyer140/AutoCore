namespace AutoCore.Database.World.Models;

/// <summary>
/// One row of wad.xml's tLootWeights: a destroyed-object CBID maps to a dropped-item CBID with a
/// relative drop weight (the authentic building/prop destruction loot table).
/// </summary>
public class LootWeightEntry
{
    public int CBIDLoot { get; set; }
    public int Weight { get; set; }
}

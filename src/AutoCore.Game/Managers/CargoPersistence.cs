namespace AutoCore.Game.Managers;

using System;
using System.Collections.Generic;
using System.Linq;
using AutoCore.Database.Char;
using AutoCore.Database.Char.Models;
using AutoCore.Game.Entities;
using AutoCore.Utils;

/// <summary>
/// Persists a character's cargo (our footprint-aware CargoGrid) across relog and map-transition. Coids
/// are map-local and regenerated, so only CBID + cell + quantity persist; items are re-instanced from
/// their clonebase on entry via <see cref="LootManager.AutoLootItem"/> (create + 0x2047). That is what
/// makes cargo reappear after a transition (the cargo-wipe-on-transition fix) and after a relog. We keep
/// our CargoGrid (the RE-verified footprint model) rather than adopting SCAR's flat InventoryManager.
/// </summary>
public static class CargoPersistence
{
    /// <summary>Write the character's current cargo to character_inventory (delete + re-insert). Called on
    /// disconnect; the in-memory CargoGrid is authoritative during a session.</summary>
    public static void Save(Character character)
    {
        var cargo = character?.CurrentVehicle?.Cargo;
        if (cargo == null || string.IsNullOrEmpty(CharContext.ConnectionString))
            return;

        var coid = character.ObjectId.Coid;
        try
        {
            using var context = new CharContext();
            context.CharacterInventories.RemoveRange(
                context.CharacterInventories.Where(r => r.CharacterCoid == coid));

            foreach (var kv in cargo.Items)
            {
                context.CharacterInventories.Add(new CharacterInventoryData
                {
                    CharacterCoid = coid,
                    Cbid = kv.Key.CBID,
                    Col = kv.Value.Col,
                    Row = kv.Value.Row,
                    Quantity = Math.Max(1, kv.Key.Quantity),
                });
            }

            context.SaveChanges();
            MissionSyncLogger.Log("CargoPersistence.Save: coid={0} wrote {1} cargo item(s)", coid, cargo.Items.Count);
        }
        catch (Exception ex)
        {
            Logger.WriteLog(LogType.Error, "CargoPersistence.Save coid={0}: {1}", coid, ex.Message);
        }
    }

    /// <summary>Read the persisted cargo snapshot (cbid, quantity) for a character.</summary>
    public static List<(int Cbid, int Quantity)> ReadSnapshot(long coid)
    {
        var result = new List<(int, int)>();
        if (string.IsNullOrEmpty(CharContext.ConnectionString))
            return result;

        try
        {
            using var context = new CharContext();
            foreach (var row in context.CharacterInventories.Where(r => r.CharacterCoid == coid).ToList())
                result.Add((row.Cbid, Math.Max(1, row.Quantity)));
        }
        catch (Exception ex)
        {
            Logger.WriteLog(LogType.Error, "CargoPersistence.ReadSnapshot coid={0}: {1}", coid, ex.Message);
        }

        return result;
    }

    /// <summary>Rebuild + re-emit the character's cargo on map entry. Snapshots the authoritative cargo
    /// (in-memory when populated = a transition; the DB otherwise = a fresh login), clears the grid, and
    /// re-instances each item with a fresh map coid via AutoLootItem so the client — which rebuilt its own
    /// object list on entry — shows them again. Intended to run once per map entry (from SyncMissions).</summary>
    public static void RestoreOnEntry(Character character)
    {
        var cargo = character?.CurrentVehicle?.Cargo;
        if (cargo == null)
            return;

        var snapshot = cargo.Items.Count > 0
            ? cargo.Items.Keys.Select(it => (it.CBID, Math.Max(1, it.Quantity))).ToList()
            : ReadSnapshot(character.ObjectId.Coid);

        if (snapshot.Count == 0)
            return;

        cargo.Clear();
        foreach (var (cbid, qty) in snapshot)
            for (var i = 0; i < qty; i++)
                LootManager.Instance.AutoLootItem(cbid, character);

        MissionSyncLogger.Log(
            "CargoPersistence.RestoreOnEntry: re-instanced {0} cargo entr(ies) for {1}",
            snapshot.Count, character.Name);
    }
}

namespace AutoCore.Game.Inventory;

using System.Collections.Generic;
using System.Linq;
using AutoCore.Game.Entities;

/// <summary>
/// Server-side cargo grid mirroring the client CVOGInventory geometry: 6 columns x (Pages * 13) rows.
/// Tracks which (col,row) each item's top-left occupies; placement is validated against item footprints
/// (clonebase InvSizeX/InvSizeY). Wire grid positions (col,row) match the client grab/drop packets, so
/// the server stays authoritative over inventory layout. See inventory-equip-system memory.
///
/// This is the Step-1 foundation: pure data + placement ops. Grab/Drop/Equip handlers (Step 2-3) build
/// on this; vehicle stat re-send on equip changes is Step 3.
/// </summary>
public class CargoGrid
{
    public const int Columns = 6;
    public const int RowsPerPage = 13;

    public int Pages { get; }
    public int Rows => Pages * RowsPerPage;

    private readonly Dictionary<SimpleObject, (int Col, int Row)> _items = new();

    /// <summary>Placement order — append-on-place / remove-on-grab, mirroring the client CVOGInventory's
    /// InsertAtTail-on-place item list (CNDDoubleList @ inst+0x2c). This is the authentic SORT TIEBREAK:
    /// verified by a live debugger read 2026-07-09 — the client orders tied items (same type/size) by the
    /// order they were last dropped, and a moved item goes to the tail (e.g. loot 18136,18137,18138 then
    /// move 18136 -> list becomes 18137,18138,18136). The server reproduces it so sort layouts match the
    /// client (my earlier "unreproducible" verdict was wrong — this is the same drop sequence the server sees).</summary>
    private readonly List<SimpleObject> _order = new();

    public CargoGrid(int pages)
    {
        Pages = pages < 1 ? 1 : pages;
    }

    /// <summary>Placed items and their top-left grid positions.</summary>
    public IReadOnlyDictionary<SimpleObject, (int Col, int Row)> Items => _items;

    /// <summary>Items in placement order (the client's InsertAtTail list) — the sort tiebreak for equal-key
    /// items. See <see cref="_order"/>.</summary>
    public IReadOnlyList<SimpleObject> PlacementOrder => _order;

    /// <summary>Item footprint in cells (clonebase InvSizeX/InvSizeY, clamped to >= 1x1).</summary>
    public static (int W, int H) Footprint(SimpleObject item)
    {
        var spec = item?.CloneBaseObject?.SimpleObjectSpecific;
        int w = spec?.InvSizeX ?? 1;
        int h = spec?.InvSizeY ?? 1;
        return (w < 1 ? 1 : w, h < 1 ? 1 : h);
    }

    public SimpleObject FindByCoid(long coid) =>
        _items.Keys.FirstOrDefault(i => i.ObjectId.Coid == coid);

    public bool Contains(SimpleObject item) => _items.ContainsKey(item);

    /// <summary>True if <paramref name="item"/>'s footprint fits at (col,row) without leaving the grid
    /// or overlapping another item (optionally ignoring one item, e.g. when re-placing it).</summary>
    public bool CanPlace(SimpleObject item, int col, int row, SimpleObject ignore = null)
    {
        var (w, h) = Footprint(item);
        if (col < 0 || row < 0 || col + w > Columns || row + h > Rows)
            return false;

        foreach (var kv in _items)
        {
            if (kv.Key == item || kv.Key == ignore)
                continue;

            var (ow, oh) = Footprint(kv.Key);
            var (oc, orow) = kv.Value;

            // AABB overlap test
            if (col < oc + ow && oc < col + w &&
                row < orow + oh && orow < row + h)
                return false;
        }

        return true;
    }

    /// <summary>First free top-left cell (row-major scan) the item fits in.</summary>
    public bool TryFindFreeSlot(SimpleObject item, out int col, out int row)
    {
        var (w, h) = Footprint(item);
        for (var r = 0; r + h <= Rows; r++)
            for (var c = 0; c + w <= Columns; c++)
                if (CanPlace(item, c, r))
                {
                    col = c;
                    row = r;
                    return true;
                }

        col = 0;
        row = 0;
        return false;
    }

    /// <summary>Place an item at an explicit (col,row); also syncs the item's InventoryPosition fields.</summary>
    public bool Place(SimpleObject item, int col, int row)
    {
        if (!CanPlace(item, col, row))
            return false;

        _items[item] = (col, row);
        item.InventoryPositionX = (byte)col;
        item.InventoryPositionY = (byte)row;
        MoveToTail(item);
        return true;
    }

    /// <summary>Atomically move a placed item — never leaves the item out of the grid.</summary>
    public bool TryMove(SimpleObject item, int col, int row)
    {
        if (!_items.ContainsKey(item))
            return false;

        if (_items[item].Col == col && _items[item].Row == row)
        {
            MoveToTail(item); // a same-cell drop is still a grab+drop on the client -> re-tails the list
            return true;
        }

        if (!CanPlace(item, col, row, ignore: item))
            return false;

        _items[item] = (col, row);
        item.InventoryPositionX = (byte)col;
        item.InventoryPositionY = (byte)row;
        MoveToTail(item);
        return true;
    }

    /// <summary>Place an item at the first free slot.</summary>
    public bool PlaceAuto(SimpleObject item) =>
        TryFindFreeSlot(item, out var c, out var r) && Place(item, c, r);

    /// <summary>Current top-left cell of a placed item.</summary>
    public bool TryGetPosition(SimpleObject item, out int col, out int row)
    {
        if (item != null && _items.TryGetValue(item, out var pos))
        {
            col = pos.Col;
            row = pos.Row;
            return true;
        }
        col = 0;
        row = 0;
        return false;
    }

    /// <summary>All placed items whose footprint overlaps <paramref name="item"/> placed at (col,row),
    /// excluding <paramref name="item"/> itself. Empty if (col,row) is out of bounds for the footprint
    /// (so callers can treat "no clean overlap" and "off-grid" identically — no swap either way).</summary>
    public List<SimpleObject> ItemsOverlapping(SimpleObject item, int col, int row)
    {
        var result = new List<SimpleObject>();
        var (w, h) = Footprint(item);
        if (col < 0 || row < 0 || col + w > Columns || row + h > Rows)
            return result;

        foreach (var kv in _items)
        {
            if (kv.Key == item)
                continue;

            var (ow, oh) = Footprint(kv.Key);
            var (oc, orow) = kv.Value;

            // AABB overlap test
            if (col < oc + ow && oc < col + w &&
                row < orow + oh && orow < row + h)
                result.Add(kv.Key);
        }

        return result;
    }

    public bool Remove(SimpleObject item)
    {
        _order.Remove(item);
        return _items.Remove(item);
    }

    /// <summary>Empty the grid (server-side). Used by cargo persistence to rebuild from a snapshot on
    /// map entry (the client rebuilds its own inventory per map, so stale coids must be re-instanced).</summary>
    public void Clear()
    {
        _items.Clear();
        _order.Clear();
    }

    /// <summary>Move an item to the tail of the placement order — mirrors the client re-adding it via
    /// InsertAtTail every time it is placed/dropped (grab removes it, drop re-appends it to the end).</summary>
    private void MoveToTail(SimpleObject item)
    {
        _order.Remove(item);
        _order.Add(item);
    }
}

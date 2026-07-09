namespace AutoCore.Game.Inventory;



using AutoCore.Game.Entities;

using AutoCore.Game.Structures;



/// <summary>

/// Cargo drop coordinate decode and mod-UI intent classification (retail sender split).

/// Wire family (grid_x &lt; 6): col=grid_x, absolute row=grid_y (rowsPerPage×page+row) from 0x00860a50.

/// Widget family (grid_x ≥ 6): item+0x58/0x59 icon coords on wire from 0x008012f0 — NOT col/row.

/// </summary>

public static class InventoryDropCoords

{

    public enum DropWireRoute

    {

        Reject,

        HardpointWidget,

        CargoWire,

        LocalPreplaceWidget,

    }



    public const byte ModUiHardpointInvSubtype = 2;

    public const int CargoPanelVisibleRows = 6;

    public const int CargoPanelLeft = 31;

    public const int CargoPanelTop = 35;

    public const int CargoCellWidth = 32;

    public const int CargoCellHeight = 21;

    public const int CargoPanelRight = 170;



    public static bool IsModUiHardpointDrop(byte invSubtype) => invSubtype == ModUiHardpointInvSubtype;

    public static bool IsWireGridPacket(byte gridX) => gridX < CargoGrid.Columns;



    public static bool IsLocalPreplaceWidgetWire(byte invSubtype, byte gridX) =>

        invSubtype == 1 && !IsWireGridPacket(gridX);



    public static DropWireRoute ClassifyDropWire(byte invSubtype, byte gridX, byte gridY, int cargoRows)

    {

        if (IsModUiHardpointDrop(invSubtype))

            return DropWireRoute.HardpointWidget;

        if (invSubtype != 1)

            return DropWireRoute.Reject;

        if (IsWireGridPacket(gridX))

            return gridY < cargoRows ? DropWireRoute.CargoWire : DropWireRoute.Reject;

        return DropWireRoute.LocalPreplaceWidget;

    }



    public static bool IsModUiCargoPanelPixel(byte gridX, byte gridY) =>

        !IsWireGridPacket(gridX) && gridX < CargoPanelRight && gridY < 56;



    public static bool IsModUiHardpointPixel(byte gridX, byte gridY)

    {

        if (IsWireGridPacket(gridX))

            return false;

        if (IsModUiCargoPanelPixel(gridX, gridY))

            return false;

        if (gridX >= CargoPanelRight && gridY < 56)

            return true;

        if (gridX < 120 && gridY >= 70 && gridY < 140)

            return true;

        if (gridX >= 180 && gridX < 200 && gridY >= 25 && gridY <= 35)

            return true;

        return gridX >= 170 && gridY >= 150;

    }



    public static bool IsSlotHardpointPixel(EquipSlot slot, byte gridX, byte gridY)

    {

        if (IsWireGridPacket(gridX) || IsModUiCargoPanelPixel(gridX, gridY))

            return false;



        return slot switch

        {

            EquipSlot.Armor => gridX >= 170 && gridY < 45,

            EquipSlot.PowerPlant => gridX < 120 && gridY >= 70 && gridY < 140,

            EquipSlot.WeaponTurret => (gridX >= 180 && gridX < 200 && gridY >= 25 && gridY <= 35)

                || (gridX >= 170 && gridY >= 150),

            EquipSlot.WeaponFront or EquipSlot.WeaponRear or EquipSlot.WeaponMelee =>

                gridX >= 170 && gridY >= 55,

            EquipSlot.RaceItem or EquipSlot.Ornament => gridX >= 170 && gridY >= 15 && gridY < 45,

            EquipSlot.Hazard => gridX < 100 && gridY >= 140,

            EquipSlot.WheelSet => gridX >= 120 && gridX < 170 && gridY >= 140,

            _ => false,

        };

    }



    public static bool TryDecodeWireGrid(byte gridX, byte gridY, int cargoRows, out int col, out int row)

    {

        col = gridX;

        row = gridY;

        if (gridX >= CargoGrid.Columns || cargoRows < 1)

            return false;

        return gridY < cargoRows;

    }



    /// <summary>LMB grab-from-equip → drop on cargo (0x008012f0 or 0x00860a50).</summary>

    public static bool TryResolveUnequipToCargo(

        CargoGrid cargo,

        SimpleObject item,

        byte gridX,

        byte gridY,

        byte invSubtype,

        out int col,

        out int row,

        out string decodePath)

    {

        col = 0;

        row = 0;

        decodePath = "reject";



        if (cargo == null || item == null)

            return false;



        var route = ClassifyDropWire(invSubtype, gridX, gridY, cargo.Rows);



        if (route == DropWireRoute.CargoWire

            && TryDecodeWireGrid(gridX, gridY, cargo.Rows, out col, out row)

            && cargo.CanPlace(item, col, row))

        {

            decodePath = "cargo-wire";

            return true;

        }



        if (route == DropWireRoute.CargoWire)

        {

            decodePath = "wire-blocked";

            return false;

        }



        // 0x008012f0: icon on wire — decode + panel scan; never hard-fail unequip if any slot fits.

        if (TryResolveCargoCell(

                cargo, item, gridX, gridY, invSubtype, panelNeighborScan: true, out col, out row, out decodePath))

            return true;



        if (cargo.CanPlace(item, 0, 0))

        {

            col = 0;

            row = 0;

            decodePath = "unequip-fallback-00";

            return true;

        }



        if (cargo.TryFindFreeSlot(item, out col, out row))

        {

            decodePath = "unequip-fallback-free";

            return true;

        }



        decodePath = "unequip-blocked";

        return false;

    }



    public static (int Col, int Row) DecodeWidgetPixelAnchor(byte pixelX, byte pixelY, int cargoRows)

    {

        var maxRow = Math.Min(CargoPanelVisibleRows - 1, Math.Max(0, cargoRows - 1));

        var relX = Math.Max(0, (int)pixelX - CargoPanelLeft);

        var relY = Math.Max(0, (int)pixelY - CargoPanelTop);

        var col = Math.Clamp(relX / Math.Max(1, CargoCellWidth), 0, CargoGrid.Columns - 1);

        var row = Math.Clamp(relY / Math.Max(1, CargoCellHeight), 0, maxRow);

        return (col, row);

    }



    private static IEnumerable<(int Col, int Row)> EnumeratePanelCandidates(int anchorCol, int anchorRow, int maxScanRow)

    {

        yield return (anchorCol, anchorRow);

        for (var c = 0; c < CargoGrid.Columns; c++)

        {

            if (c != anchorCol)

                yield return (c, anchorRow);

        }



        for (var r = 0; r <= maxScanRow; r++)

        {

            if (r == anchorRow)

                continue;

            for (var c = 0; c < CargoGrid.Columns; c++)

                yield return (c, r);

        }

    }



    public static bool TryResolveCargoCell(

        CargoGrid cargo,

        SimpleObject item,

        byte gridX,

        byte gridY,

        byte invSubtype,

        bool panelNeighborScan,

        out int col,

        out int row,

        out string decodePath)

    {

        col = 0;

        row = 0;

        decodePath = "reject";



        if (cargo == null || item == null)

            return false;



        if (IsModUiHardpointDrop(invSubtype))

            return false;



        var ignore = cargo.Contains(item) ? item : null;



        if (IsWireGridPacket(gridX)

            && TryDecodeWireGrid(gridX, gridY, cargo.Rows, out col, out row)

            && cargo.CanPlace(item, col, row, ignore))

        {

            decodePath = "wire-grid";

            return true;

        }



        if (IsWireGridPacket(gridX))

        {

            decodePath = "wire-blocked";

            return false;

        }



        if (!IsModUiCargoPanelPixel(gridX, gridY))

        {

            decodePath = "not-cargo-panel";

            return false;

        }



        var (anchorCol, anchorRow) = DecodeWidgetPixelAnchor(gridX, gridY, cargo.Rows);

        var maxScanRow = Math.Min(CargoPanelVisibleRows - 1, cargo.Rows - 1);



        if (cargo.CanPlace(item, anchorCol, anchorRow, ignore))

        {

            col = anchorCol;

            row = anchorRow;

            decodePath = "widget-anchor";

            return true;

        }



        if (!panelNeighborScan)

        {

            decodePath = "widget-blocked";

            return false;

        }



        foreach (var (c, r) in EnumeratePanelCandidates(anchorCol, anchorRow, maxScanRow))

        {

            if (c < 0 || c >= CargoGrid.Columns || r < 0 || r >= cargo.Rows)

                continue;

            if (!cargo.CanPlace(item, c, r, ignore))

                continue;

            col = c;

            row = r;

            decodePath = "panel-scan";

            return true;

        }



        decodePath = "panel-blocked";

        return false;

    }



    public static bool TryHardpointEquipIntent(

        byte invSubtype,

        byte gridX,

        byte gridY,

        EquipSlot? inferSlot,

        DropWireRoute route = DropWireRoute.Reject)

    {

        if (IsModUiHardpointDrop(invSubtype))

            return true;

        if (inferSlot != null && IsSlotHardpointPixel(inferSlot.Value, gridX, gridY))

            return true;

        if (IsModUiHardpointPixel(gridX, gridY))

            return true;

        if (route == DropWireRoute.LocalPreplaceWidget && !IsModUiCargoPanelPixel(gridX, gridY))

            return true;

        return false;

    }



    public static bool TryReEquipCancelIntent(

        byte invSubtype,

        byte gridX,

        byte gridY,

        EquipSlot equipSlot,

        bool cursorFromEquip)

    {

        if (!cursorFromEquip)

            return false;

        if (IsModUiHardpointDrop(invSubtype))

            return true;

        return IsSlotHardpointPixel(equipSlot, gridX, gridY);

    }



    public static (byte GridX, byte GridY) CargoDropAckGrid(

        byte packetGridX,

        byte packetGridY,

        int resolvedCol,

        int resolvedRow,

        DropWireRoute route = DropWireRoute.Reject)

    {

        // RC2: ack MUST equal the cell the server actually placed the item in. Acking raw request
        // coords for a left-edge pixel drop (misread as row 48) makes the client AddItem at a
        // nonexistent cell -> 'Dropping failed to add to inventory' -> the held module is DESTROYED.
        _ = packetGridX; _ = packetGridY; _ = route;

        return ((byte)resolvedCol, (byte)resolvedRow);

    }

}



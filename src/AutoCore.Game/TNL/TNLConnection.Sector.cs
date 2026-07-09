namespace AutoCore.Game.TNL;

using System.Text.Json;
using System.Linq;
using AutoCore.Database.Char;
using AutoCore.Game.Entities;
using AutoCore.Game.Managers;
using AutoCore.Game.Packets.Global;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Structures;
using AutoCore.Utils;
using AutoCore.Database.Char.Models;
using AutoCore.Game.Constants;
using AutoCore.Game.Inventory;

public partial class TNLConnection
{
    private void HandleTransferFromGlobalPacket(BinaryReader reader)
    {
        _sectorStage3Complete = false;

        var packet = new TransferFromGlobalPacket();
        packet.Read(reader);

        // TODO: validate security key with info received from communicator or DB value or something...
        using var context = new CharContext();

        CurrentCharacter = ObjectManager.Instance.GetOrLoadCharacter(packet.CharacterCoid, context);
        if (CurrentCharacter == null)
        {
            Disconnect("Invalid character");

            return;
        }

        if (!LoginManager.Instance.LoginToSector(this, CurrentCharacter.AccountId))
        {
            Disconnect("Invalid Username or password!");

            return;
        }

        var mapInfoPacket = new MapInfoPacket();

        var map = MapManager.Instance.GetMap(CurrentCharacter.LastTownId);

        CurrentCharacter.SetOwningConnection(this);
        CurrentCharacter.GMLevel = Account.Level;
        CurrentCharacter.SetMap(map);
        CurrentCharacter.CurrentVehicle.SetMap(map);

        map.Fill(mapInfoPacket);

        SendGamePacket(mapInfoPacket, skipOpcode: true);
    }

    private void HandleTransferFromGlobalStage2Packet(BinaryReader reader)
    {
        var packet = new TransferFromGlobalPacket();
        packet.Read(reader);

        var character = ObjectManager.Instance.GetCharacter(packet.CharacterCoid);
        if (character == null)
        {
            Disconnect("Invalid character");

            return;
        }

        SendGamePacket(new TransferFromGlobalStage3Packet
        {
            SecurityKey = packet.SecurityKey,
            CharacterCoid = packet.CharacterCoid,
            PositionX = character.Position.X,
            PositionY = character.Position.Y,
            PositionZ = character.Position.Z
        });
    }

    private void HandleTransferFromGlobalStage3Packet(BinaryReader reader)
    {
        var packet = new TransferFromGlobalStage3Packet();
        packet.Read(reader);

        var character = ObjectManager.Instance.GetCharacter(packet.CharacterCoid);
        if (character == null)
        {
            Disconnect("Invalid character");

            return;
        }

        if (!Ghosting)
            ActivateGhosting();

        character.CreateGhost();
        character.CurrentVehicle.CreateGhost();

        SetScopeObject(character.Ghost);

        // Avoid ghosting player's own character to themselves to prevent duplicate client-side character objects and unequip crashes.
        // ObjectLocalScopeAlways(character.Ghost);
        // The vehicle ghost scoping is managed after the physics guard in TNLConnection.cs
        // ObjectLocalScopeAlways(character.CurrentVehicle.Ghost);

        var charPacket = new CreateCharacterExtendedPacket();
        var vehiclePacket = new CreateVehicleExtendedPacket();

        character.WriteToPacket(charPacket);
        character.CurrentVehicle.WriteToPacket(vehiclePacket);

        // Char and vehicle MUST share scope (Ghidra-verified): the vehicle applicator
        // (CVOGVehicle_ApplyCreatePacket @0x505270) looks up the owner char using the VEHICLE's
        // scope flag, and the char applicator (FUN_00521310 @0x521310) looks up the vehicle using
        // the CHARACTER's scope flag. A char=local/vehicle=global mismatch makes BOTH lookups miss
        // the other hash, so neither LinkVehicle runs and char+0x250 stays NULL (-> inventory/unequip
        // AV at 0x008c34a2). Vehicle must stay global for rendering/physics, so make the char global too.
        // (The old duplicate-ghost problem came from ObjectLocalScopeAlways above, not this flag.)
        charPacket.ObjectId = new TFID(character.ObjectId.Coid, true);
        vehiclePacket.ObjectId = new TFID(character.CurrentVehicle.ObjectId.Coid, true);

        // Option C / FUN_005c9120 @0x005c91df: UsingVehicle==0 skips FUN_004bc180 primary coid-hash
        // registration; only FUN_00524890 registers the +0xDA0 clone base whose vtbl+0x1d4
        // GetActiveVehicle returns 0 → unequip destroy branch (0x00813c37). Keep UsingVehicle=true
        // (Character.WriteToPacket default for non-town maps) so hash matches conn+0xE98.
        MissionSyncLogger.Log(
            "Stage3: CreateCharacterExtended char={0} UsingVehicle={1} map={2} charTfid={3} vehicleTfid={4} quests={5} build={6}",
            character.Name,
            charPacket.UsingVehicle,
            character.Map?.ContinentId,
            character.ObjectId,
            character.CurrentVehicle?.ObjectId,
            charPacket.NumCurrentQuests,
            BuildInfo.MissionSyncBuildTag);

        SetOutgoingPacketTag("stage3");
        try
        {
            // Vehicle first so char applicator (FUN_00521310) can resolve vehicle COID from hash.
            SendGamePacket(vehiclePacket);
            SendGamePacket(charPacket);

            // Push the persisted stat block so attributes/currency/xp/mana show on login (not defaults).
            if (character.Stats != null)
                SendGamePacket(character.BuildStatsPacket());

            // 0x206C/0x206B are gated on IsSectorStage3Complete — enable after char packet lands.
            _sectorStage3Complete = true;

            // Arm the entry-transfer deferral: any map transfer before the client's first movement is
            // held until it settles (avoids the mid-entry MapInfo teardown that AVs mutant login).
            ResetEntryMovementGate();
        }
        finally
        {
            ClearOutgoingPacketTag();
        }

        NetworkBurstLogger.LogEvent(
            PlayerCoid,
            character.Name,
            $"stage3 map={character.Map?.ContinentId} spawnOwner={character.Map?.GetPlayerSpawnOwnerCoid() ?? -1} vehicle={character.CurrentVehicle?.ObjectId}");

        Logger.WriteLog(LogType.Debug,
            "TransferFromGlobalStage3: spawnOwner={0} quests={1}",
            character.Map?.GetPlayerSpawnOwnerCoid() ?? -1,
            character.CurrentQuests.Count);

        SendSoloConvoyFullInfo(character, "stage3");

        ScheduleMissionSync(character);

        // Burst 0x20B7 hash before first grant tick — stagger alone caused ~10s grant (probe: 14137 MISS).
        if (character.Map?.ContinentId == 707)
            TryPrimeTutorialSectorHash(character, "stage3-burst");
    }

    private void HandleCreatureMovedPacket(BinaryReader reader)
    {
        var packet = new CreatureMovedPacket();
        packet.Read(reader);

        CurrentCharacter.HandleMovement(packet);
    }

    private void HandleVehicleMovedPacket(BinaryReader reader)
    {
        var packet = new VehicleMovedPacket();
        packet.Read(reader);

        CurrentCharacter.CurrentVehicle.HandleMovement(packet);

        // First movement after entry = client has settled on the current map. Now it's safe to run any
        // entry-transfer that was deferred (would otherwise have torn down the avatar mid-entry).
        if (!_hasMovedSinceEntry)
        {
            _hasMovedSinceEntry = true;
            if (DeferredEntryTransferMapId is int deferredMap)
            {
                DeferredEntryTransferMapId = null;
                Logger.WriteLog(LogType.Debug, $"Executing deferred entry transfer -> map={deferredMap} for {CurrentCharacter?.Name}");
                MapManager.Instance.TransferCharacterToMap(CurrentCharacter, deferredMap);
            }
        }

        OnPlayerVehicleMoved();
    }

    private void HandleStuntCompletePacket(BinaryReader reader)
    {
        var packet = new StuntCompletePacket();
        packet.Read(reader);
        LogStuntGateCoordinateProbe(packet);
    }

    private void HandleUpdateFirstTimeFlagsRequest(BinaryReader reader)
    {
        // #region agent log
        try { var logData = new { location = "TNLConnection.Sector.cs:123", message = "HandleUpdateFirstTimeFlagsRequest entry", data = new { accountId = Account?.Id, hasAccount = Account != null }, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sessionId = "debug-session", runId = "run1", hypothesisId = "A" }; File.AppendAllText(@"c:\Users\josh\Documents\GitHub\AutoCore\.cursor\debug.log", System.Text.Json.JsonSerializer.Serialize(logData) + "\n"); } catch { }
        // #endregion

        var packet = new UpdateFirstTimeFlagsRequestPacket();
        packet.Read(reader);

        // #region agent log
        try { var logData = new { location = "TNLConnection.Sector.cs:129", message = "Packet read complete", data = new { FirstFlags1 = packet.FirstFlags1, FirstFlags2 = packet.FirstFlags2, FirstFlags3 = packet.FirstFlags3, FirstFlags4 = packet.FirstFlags4 }, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sessionId = "debug-session", runId = "run1", hypothesisId = "B" }; File.AppendAllText(@"c:\Users\josh\Documents\GitHub\AutoCore\.cursor\debug.log", System.Text.Json.JsonSerializer.Serialize(logData) + "\n"); } catch { }
        // #endregion

        if (Account == null)
        {
            // #region agent log
            try { var logData = new { location = "TNLConnection.Sector.cs:135", message = "Account is null, cannot save", data = new { }, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sessionId = "debug-session", runId = "run1", hypothesisId = "D" }; File.AppendAllText(@"c:\Users\josh\Documents\GitHub\AutoCore\.cursor\debug.log", System.Text.Json.JsonSerializer.Serialize(logData) + "\n"); } catch { }
            // #endregion
            Logger.WriteLog(LogType.Error, "HandleUpdateFirstTimeFlagsRequest: Account is null");
            return;
        }

        // #region agent log
        try { var logData = new { location = "TNLConnection.Sector.cs:142", message = "Before DB update", data = new { accountId = Account.Id, currentFlags1 = Account.FirstFlags1, currentFlags2 = Account.FirstFlags2, currentFlags3 = Account.FirstFlags3, currentFlags4 = Account.FirstFlags4 }, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sessionId = "debug-session", runId = "run1", hypothesisId = "C" }; File.AppendAllText(@"c:\Users\josh\Documents\GitHub\AutoCore\.cursor\debug.log", System.Text.Json.JsonSerializer.Serialize(logData) + "\n"); } catch { }
        // #endregion

        using var context = new CharContext();
        var account = context.Accounts.FirstOrDefault(a => a.Id == Account.Id);
        
        if (account == null)
        {
            // #region agent log
            try { var logData = new { location = "TNLConnection.Sector.cs:150", message = "Account not found in DB", data = new { accountId = Account.Id }, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sessionId = "debug-session", runId = "run1", hypothesisId = "E" }; File.AppendAllText(@"c:\Users\josh\Documents\GitHub\AutoCore\.cursor\debug.log", System.Text.Json.JsonSerializer.Serialize(logData) + "\n"); } catch { }
            // #endregion
            Logger.WriteLog(LogType.Error, $"HandleUpdateFirstTimeFlagsRequest: Account {Account.Id} not found in database");
            return;
        }

        account.FirstFlags1 = packet.FirstFlags1;
        account.FirstFlags2 = packet.FirstFlags2;
        account.FirstFlags3 = packet.FirstFlags3;
        account.FirstFlags4 = packet.FirstFlags4;

        // #region agent log
        try { var logData = new { location = "TNLConnection.Sector.cs:161", message = "Before SaveChanges", data = new { accountId = account.Id, newFlags1 = account.FirstFlags1, newFlags2 = account.FirstFlags2, newFlags3 = account.FirstFlags3, newFlags4 = account.FirstFlags4 }, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sessionId = "debug-session", runId = "run1", hypothesisId = "C" }; File.AppendAllText(@"c:\Users\josh\Documents\GitHub\AutoCore\.cursor\debug.log", System.Text.Json.JsonSerializer.Serialize(logData) + "\n"); } catch { }
        // #endregion

        try
        {
            context.SaveChanges();
            
            // #region agent log
            try { var logData = new { location = "TNLConnection.Sector.cs:168", message = "SaveChanges succeeded", data = new { accountId = account.Id }, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sessionId = "debug-session", runId = "run1", hypothesisId = "C" }; File.AppendAllText(@"c:\Users\josh\Documents\GitHub\AutoCore\.cursor\debug.log", System.Text.Json.JsonSerializer.Serialize(logData) + "\n"); } catch { }
            // #endregion

            // Update the in-memory Account object
            Account.FirstFlags1 = account.FirstFlags1;
            Account.FirstFlags2 = account.FirstFlags2;
            Account.FirstFlags3 = account.FirstFlags3;
            Account.FirstFlags4 = account.FirstFlags4;

            // #region agent log
            try { var logData = new { location = "TNLConnection.Sector.cs:177", message = "After SaveChanges and memory update", data = new { accountId = Account.Id, savedFlags1 = Account.FirstFlags1, savedFlags2 = Account.FirstFlags2, savedFlags3 = Account.FirstFlags3, savedFlags4 = Account.FirstFlags4 }, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sessionId = "debug-session", runId = "run1", hypothesisId = "C" }; File.AppendAllText(@"c:\Users\josh\Documents\GitHub\AutoCore\.cursor\debug.log", System.Text.Json.JsonSerializer.Serialize(logData) + "\n"); } catch { }
            // #endregion

            Logger.WriteLog(LogType.Network, $"HandleUpdateFirstTimeFlagsRequest: Successfully updated FirstTimeFlags for account {Account.Id}");
        }
        catch (Exception ex)
        {
            // #region agent log
            try { var logData = new { location = "TNLConnection.Sector.cs:185", message = "SaveChanges exception", data = new { accountId = account.Id, error = ex.Message, stackTrace = ex.StackTrace }, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), sessionId = "debug-session", runId = "run1", hypothesisId = "C" }; File.AppendAllText(@"c:\Users\josh\Documents\GitHub\AutoCore\.cursor\debug.log", System.Text.Json.JsonSerializer.Serialize(logData) + "\n"); } catch { }
            // #endregion
            Logger.WriteLog(LogType.Error, $"HandleUpdateFirstTimeFlagsRequest: Exception saving to database: {ex.Message}");
        }
    }

    private void HandleUseObjectPacket(BinaryReader reader)
    {
        if (CurrentCharacter == null)
            return;

        var packet = new UseObjectPacket();
        try
        {
            packet.Read(reader);
        }
        catch (Exception ex)
        {
            Logger.WriteLog(LogType.Error, "HandleUseObjectPacket: parse failed: {0}", ex.Message);
            return;
        }

        NpcInteractHandler.HandleUseObject(this, packet);
    }

    private void HandleRequestObjectPacket(BinaryReader reader)
    {
        var packet = new RequestObjectPacket();
        try
        {
            packet.Read(reader);
        }
        catch (Exception ex)
        {
            Logger.WriteLog(LogType.Error, "HandleRequestObjectPacket: parse failed: {0}", ex.Message);
            return;
        }

        // Live-verified wire format 2026-07-06 (breakpoint on the client's CVOGClient_SendGameplayPacket).
        // The client sends this - retrying roughly every 10s while unanswered - when it references a
        // COID it doesn't have full object data for. We don't yet know what response (if any) the
        // client expects for a resolved object (likely a Create*Packet re-send, but the exact opcode
        // wasn't confirmed), so this currently just resolves+logs to stop it being a genuine unhandled
        // opcode; an unresolved coid has nothing we can usefully answer with anyway.
        var obj = CurrentCharacter?.Map?.GetObjectByCoid(packet.Coid);
        Logger.WriteLog(LogType.Debug,
            "RequestObject: char={0} coid={1} global={2} resolved={3}",
            CurrentCharacter?.Name,
            packet.Coid,
            packet.Global,
            obj?.GetType().Name ?? "not found");
    }

    private void HandleMissionDialogResponse(BinaryReader reader)
    {
        // Genesis.Shared: MissionDialogResponse = 0x206E (client OK on NPC mission dialog).
        // Server→client dialog opener is MissionDialog = 0x206D (NpcMissionDialogPacket).

        var payloadStart = reader.BaseStream.Position;
        var payloadEnd = reader.BaseStream.Length;
        var payloadSize = (int)(payloadEnd - payloadStart);
        if (payloadSize > 0 && payloadSize <= 128)
        {
            var raw = reader.ReadBytes(payloadSize);
            Logger.WriteLog(LogType.Debug,
                "HandleMissionDialogResponse: raw payload ({0}): {1}",
                raw.Length,
                string.Join(' ', raw.Select(b => b.ToString("X2"))));
            reader = new BinaryReader(new MemoryStream(raw));
        }

        var packet = new MissionDialogResponsePacket();

        try
        {
            packet.Read(reader);
        }
        catch (Exception ex)
        {
            Logger.WriteLog(LogType.Error, "HandleMissionDialogResponse: parse failed: {0}", ex.Message);
            return;
        }

        Logger.WriteLog(LogType.Debug,
            "HandleMissionDialogResponse: mission={0} accepted={1} npc={2} payloadBytes={3}",
            packet.MissionId,
            packet.Accepted,
            packet.MissionGiver.Coid,
            payloadSize);

        if (CurrentCharacter == null)
            return;

        NpcInteractHandler.HandleMissionDialogResponse(this, packet);
    }

    private void HandleItemPickupPacket(BinaryReader reader)
    {
        if (CurrentCharacter == null || CurrentCharacter.Map == null)
        {
            Logger.WriteLog(LogType.Error, "HandleItemPickupPacket: Character or Map is null");
            return;
        }

        var packet = new ItemPickupPacket();
        packet.Read(reader);

        // Find the item in the map
        var item = CurrentCharacter.Map.GetObjectByCoid(packet.ItemId.Coid);
        if (item == null)
        {
            Logger.WriteLog(LogType.Debug, $"HandleItemPickupPacket: Item {packet.ItemId.Coid} not found in map");
            return;
        }

        // Verify the item is a pickupable item (SimpleObject or derived types)
        if (item is not SimpleObject simpleObject)
        {
            Logger.WriteLog(LogType.Error, $"HandleItemPickupPacket: Item {packet.ItemId.Coid} is not a SimpleObject");
            return;
        }

        // Check distance - player should be near the item to pick it up
        var distance = CurrentCharacter.CurrentVehicle.Position.DistSq(item.Position);
        const float maxPickupDistanceSq = 100.0f; // 10 units max distance
        if (distance > maxPickupDistanceSq)
            return; // silent: the client auto-polls pickup ~10Hz while a drop sits nearby — do NOT log the flood

        Logger.WriteLog(LogType.Debug, $"HandleItemPickupPacket: Player {CurrentCharacter.Name} picking up item {packet.ItemId.Coid} (CBID: {simpleObject.CBID})");

        // Deliver the item into the picker's cargo. The ground object is a LOCAL-scoped world object; delivery
        // creates a FRESH global inventory copy (Create + 0x2047), because the add-item handler resolves the
        // item in the client GLOBAL entity list. So the world copy and the inventory copy are different objects.
        var delivered = LootManager.Instance.AutoLootItem(simpleObject.CBID, CurrentCharacter);

        // Save item info before removing from map
        var itemObjectId = item.ObjectId;
        var map = CurrentCharacter.Map;

        // Remove the ground copy from the world (SetMap(null) handles calling LeaveMap internally)
        item.SetMap(null);

        // Broadcast destroy packet to all players in the map so they remove the ground item client-side
        var destroyPacket = new DestroyObjectPacket(itemObjectId);
        foreach (var character in map.Objects.Values.OfType<Character>().Where(c => c.OwningConnection != null))
        {
            character.OwningConnection.SendGamePacket(destroyPacket);
        }

        Logger.WriteLog(LogType.Debug, $"HandleItemPickupPacket: Item {packet.ItemId.Coid} picked up (delivered={delivered}), ground copy removed");
    }

    private string DropDiagItemLocation(Vehicle vehicle, SimpleObject item)
    {
        if (vehicle == null || item == null)
            return "missing";
        if (ReferenceEquals(item, _heldItem))
            return "held(cursor)";
        var slot = vehicle.FindEquippedSlot(item);
        if (slot != null)
            return $"equipped:{slot}";
        if (vehicle.Cargo?.Contains(item) == true)
            return $"cargo:({item.InventoryPositionX},{item.InventoryPositionY})";
        return "unknown";
    }

    /// <summary>Re-insert a module that fell out of cargo+equip tracking (Remove-before-Place bug, etc.).</summary>
    private static void TryRecoverOrphanedCargoItem(Vehicle vehicle, SimpleObject item)
    {
        if (item == null || vehicle?.Cargo == null)
            return;
        if (vehicle.Cargo.Contains(item) || vehicle.FindEquippedSlot(item) != null)
            return;

        if (vehicle.Cargo.PlaceAuto(item))
        {
            Logger.WriteLog(LogType.Debug,
                "DROPDIAG ORPHAN-RECOVER coid={0} cargo=({1},{2})",
                item.ObjectId?.Coid ?? -1, item.InventoryPositionX, item.InventoryPositionY);
        }
    }

    private void DropDiagLog2037(string branch, InventoryDropResponsePacket resp, bool sent203e = false)
    {
        Logger.WriteLog(LogType.Debug,
            "DROPDIAG 0x2037 branch={0} Success={1} InvType={2} Grid=({3},{4}) Swap={5} SwapCoid={6} ItemCoid={7} sent203E={8}",
            branch, resp.Success, resp.InvType, resp.GridX, resp.GridY, resp.Swap, resp.SwapCoid, resp.Coid, sent203e);
    }

    private void HandleInventoryGrabPacket(BinaryReader reader)
    {
        var packet = new InventoryGrabPacket();
        packet.Read(reader);

        var vehicle = CurrentCharacter?.CurrentVehicle;

        // If the player is somehow already holding a DIFFERENT item (no intervening drop), return it to the
        // grid first so an off-grid held item is never orphaned by a fresh grab.
        if (_heldItem != null && _heldItem.ObjectId?.Coid != packet.Coid)
            ReturnHeldItemToGrid(vehicle);

        var item = ResolveHeldOrFind(vehicle, packet.Coid);
        var slot = (item != null && vehicle != null) ? vehicle.FindEquippedSlot(item) : null;

        Logger.WriteLog(LogType.Debug,
            "DROPDIAG GRAB-IN coid={0} clientInvType={1} subtype={2} cursorCoid={3} cursorFromEquip={4} itemLoc={5} equipSlot={6}",
            packet.Coid, packet.InvType, packet.ItemSubtype, _cursorItemCoid, _cursorGrabbedFromEquipSlot,
            DropDiagItemLocation(vehicle, item), slot?.ToString() ?? "-");

        var resp = new InventoryGrabResponsePacket { Coid = packet.Coid };
        if (item != null && vehicle != null)
        {
            resp.ItemGlobal = item.ObjectId?.Global ?? true;
            var inCargo = vehicle.Cargo?.FindByCoid(packet.Coid) != null;
            // Grab response InvType drives FUN_0093d6e0 @0x0093d6e0: 1=cargo RemoveItem, 2=equip vtbl+0x2ac.
            // Equipped -> 2; everything else (a cargo item, or an already-held cursor item) -> 1 (cargo).
            resp.InvType = slot != null ? (byte)2 : (byte)1;
            resp.GridY = item.InventoryPositionY;
            resp.Success = true;

            var reqCount = packet.RequestedCount;
            if (slot == null && inCargo && item.Quantity > 1 && reqCount > 0 && reqCount < item.Quantity)
            {
                // PARTIAL SPLIT (shift+LMB, number pad): peel reqCount off the stack into a NEW held object; the
                // SOURCE stays in the grid (reduced). The client (@0x811be0, SplitFlag byte@+0x20 != 0) likewise
                // reduces the source by count@+0x1c and creates a new object with coid@+0x28 (int64) + qty=count
                // on the cursor. No Create packet is needed — the client builds the split from its own CBID.
                var map = CurrentCharacter?.Map;
                long splitCoid = map != null ? map.LocalCoidCounter++ : -1;
                var splitObj = ClonedObjectBase.AllocateNewObjectFromCBID(item.CBID) as SimpleObject;
                if (splitObj != null && splitCoid >= 0)
                {
                    splitObj.SetCoid(splitCoid, true);
                    splitObj.LoadCloneBase(item.CBID);
                    splitObj.Quantity = reqCount;
                    item.Quantity -= reqCount;   // reduce the source (stays in the cargo grid)
                    _heldItem = splitObj;
                    resp.SplitFlag = 1;
                    resp.SplitCoid = splitCoid;
                    resp.Count = reqCount;
                    Logger.WriteLog(LogType.Debug,
                        "SPLITDIAG coid={0} reqCount={1} source-> qty{2} split-> coid{3} qty{4}",
                        packet.Coid, reqCount, item.Quantity, splitCoid, reqCount);
                }
                else
                {
                    resp.Count = item.Quantity < 1 ? 1 : item.Quantity;
                    vehicle.Cargo.Remove(item);
                    _heldItem = item;
                }
            }
            else
            {
                // WHOLE grab: take the entire object onto the cursor (SplitFlag stays 0). Send the FULL quantity
                // so the client's DoItemGrab(count) grabs the whole stack, matching the server's whole-object
                // _heldItem. A CARGO item is removed from the grid into _heldItem (off-grid) so server + client
                // agree it is on the cursor; an EQUIPPED item stays in its slot (fate resolved on drop) but is
                // also tracked as held. This off-grid held model is what makes cargo<->cargo SWAP consistent.
                resp.Count = item.Quantity < 1 ? 1 : item.Quantity;
                if (slot == null && inCargo)
                    vehicle.Cargo.Remove(item);
                _heldItem = item;
            }
        }

        SendGamePacket(resp, skipOpcode: true);

        if (resp.Success)
        {
            // On a split the cursor holds the NEW split object, not the source coid.
            _cursorItemCoid = _heldItem?.ObjectId?.Coid ?? packet.Coid;
            _cursorGrabbedFromEquipSlot = slot != null;
        }
        else
        {
            _heldItem = null;
        }

        Logger.WriteLog(LogType.Debug,
            "DROPDIAG GRAB-OUT coid={0} respInvType={1} success={2} cursorCoid={3} cursorFromEquip={4} equipSlot={5} held={6}",
            packet.Coid, resp.InvType, resp.Success, _cursorItemCoid, _cursorGrabbedFromEquipSlot,
            slot?.ToString() ?? "-", _heldItem?.ObjectId?.Coid ?? -1);
        Logger.WriteLog(LogType.Debug,
            "GRABDIAG coid={0} invType={1} subtype={2} found={3} slot={4} respInvType={5} count={6} gridY={7} success={8}",
            packet.Coid, packet.InvType, packet.ItemSubtype, item != null, slot, resp.InvType, resp.Count, resp.GridY, resp.Success);
    }

    /// <summary>Post-0x2037 hardpoint visual sync. Client @0x813bf0: targetInv=1 runs AddItem again and
    /// fails ("cannot be changed at this time") because 0x2037 already placed the item. targetInv=0 skips
    /// AddItem but still runs vtbl+0x2ac unequip and mod-UI refresh.</summary>
    private void SendUnequipSync(Vehicle vehicle, SimpleObject item, bool afterDropAck = false)
    {
        var unequipResp = new InventoryUnequipResponsePacket
        {
            ItemCoid = item.ObjectId.Coid,
            ItemGlobal = item.ObjectId.Global,
            CharCoid = vehicle.ObjectId.Coid,
            CharGlobal = vehicle.ObjectId.Global,
            CargoX = item.InventoryPositionX,
            CargoY = item.InventoryPositionY,
            TargetInvType = afterDropAck ? (byte)0 : (byte)1,
        };
        Logger.WriteLog(LogType.Debug,
            "DROPDIAG 0x203E itemCoid={0} itemGlobal={1} lookupVehCoid={2} lookupVehGlobal={3} cargo=({4},{5}) targetInv={6} afterDropAck={7}",
            unequipResp.ItemCoid, unequipResp.ItemGlobal, unequipResp.CharCoid, unequipResp.CharGlobal,
            unequipResp.CargoX, unequipResp.CargoY, unequipResp.TargetInvType, afterDropAck);
        SendGamePacket(unequipResp, skipOpcode: true);
    }

    private void SendEquipSync(Vehicle vehicle, SimpleObject item, SimpleObject swappedItem, byte swappedX, byte swappedY)
    {
        var equipResp = new InventoryEquipResponsePacket
        {
            ItemCoid = item.ObjectId.Coid,
            ItemGlobal = true,
            CharCoid = vehicle.ObjectId.Coid,
            CharGlobal = vehicle.ObjectId.Global,
            SwappedItemCoid = swappedItem?.ObjectId?.Coid ?? -1,
            // Clean equip path @0x813f40 L139-141: byte+0x38==1 and swap coid -1 → FUN_007fc150 clear cursor.
            SwappedItemGlobal = true,
            SwappedItemX = swappedX,
            SwappedItemY = swappedY,
            SwappedItemInvType = 1,
        };
        SendGamePacket(equipResp, skipOpcode: true);
    }

    /// <summary>Clear LMB drop wait: RPC 0x2037, payload opcode 0x203B (handler early exit @0x813bca).</summary>
    private void SendDropWaitClear203b(long itemCoid)
    {
        SendGamePacket(new InventoryDropWaitClearPacket { Coid = itemCoid }, skipOpcode: true);
        Logger.WriteLog(LogType.Debug, "DROPDIAG 0x2037-wait-clear payload=0x203B coid={0}", itemCoid);
    }

    /// <summary>0x2037 drop ack InvType for cargo (Net_HandleInventoryDropResponse @0x813730 case 1).</summary>
    private const byte CargoDropInvType = 1;

    private static EquipSlot? InferSlotFromDropSubtype(byte invSubtype, Vehicle vehicle, SimpleObject item) =>
        vehicle.InferEquipSlot(item);

    private void HandleInventoryDropPacket(BinaryReader reader)
    {
        var packet = new InventoryDropPacket();
        packet.Read(reader);

        var vehicle = CurrentCharacter?.CurrentVehicle;
        var item = ResolveHeldOrFind(vehicle, packet.Coid);

        var resp = new InventoryDropResponsePacket
        {
            Coid = packet.Coid,
            ItemGlobal = item?.ObjectId?.Global ?? true,
            GridX = packet.Col,
            GridY = packet.Row,
            InvType = CargoDropInvType,
        };

        var equipSlot = (item != null && vehicle != null) ? vehicle.FindEquippedSlot(item) : null;
        var isHeld = _heldItem != null && ReferenceEquals(item, _heldItem);

        Logger.WriteLog(LogType.Debug,
            "DROPDIAG DROP-IN coid={0} cell=({1},{2}) subtype={3} mode={4} hardpoint={5} cursorCoid={6} cursorFromEquip={7} itemLoc={8} equipSlot={9}",
            packet.Coid, packet.Col, packet.Row, packet.InvSubtype, packet.Mode, packet.IsHardpointEquip,
            _cursorItemCoid, _cursorGrabbedFromEquipSlot, DropDiagItemLocation(vehicle, item), equipSlot?.ToString() ?? "-");

        if (item == null || vehicle == null)
        {
            // Defensive: if something is held but this drop didn't resolve to it, restore it so it is not
            // orphaned off-grid.
            if (_heldItem != null && vehicle != null)
                ReturnHeldItemToGrid(vehicle);
            resp.Success = false;
            SendGamePacket(resp, skipOpcode: true);
            Logger.WriteLog(LogType.Debug, "DROPDIAG DROP-BRANCH REJECT-NOITEM coid={0}", packet.Coid);
            return;
        }

        // HARDPOINT EQUIP (held/cargo item -> hardpoint slot). Client sends the 0xFF/0xFF sentinel (or mode 2).
        if (packet.IsHardpointEquip)
        {
            HandleDropHardpointEquip(resp, packet, vehicle, item);
            return;
        }

        // Equipped module dragged to a cargo cell (LMB unequip) — the grab left it in its slot server-side.
        if (equipSlot != null)
        {
            HandleDropUnequipToCargo(resp, packet, vehicle, item, equipSlot.Value);
            return;
        }

        // Held cargo item dropped onto a cargo cell: place / swap / snap-back.
        if (isHeld)
        {
            HandleDropHeldToCargo(resp, packet, vehicle, item);
            return;
        }

        // Item is in cargo but was never grabbed onto the cursor (defensive) — treat as a plain move.
        if (vehicle.Cargo?.FindByCoid(packet.Coid) != null)
        {
            var moved = vehicle.Cargo.TryMove(item, packet.Col, packet.Row);
            resp.Success = true;
            resp.InvType = CargoDropInvType;
            resp.GridX = (byte)(moved ? packet.Col : item.InventoryPositionX);
            resp.GridY = (byte)(moved ? packet.Row : item.InventoryPositionY);
            SendGamePacket(resp, skipOpcode: true);
            DropDiagLog2037("CARGO-MOVE-NOGRAB", resp);
            ClearCursor();
            return;
        }

        // Nowhere to be found — ack failure, change nothing.
        resp.Success = false;
        SendGamePacket(resp, skipOpcode: true);
        Logger.WriteLog(LogType.Debug,
            "DROPDIAG DROP-BRANCH REJECT-NOWHERE coid={0} cell=({1},{2}) mode={3}",
            packet.Coid, packet.Col, packet.Row, packet.Mode);
    }

    /// <summary>Safety net for a drop that cannot be completed. NEVER sends Success=0 for a real item (that
    /// makes the client DESTROY the cursor item). If the item is still equipped, RE-EQUIP it (0x203C, which
    /// also clears the cursor); otherwise restore it to the grid (an off-grid held item is placed back) and
    /// re-ack its cell. Always clears the cursor.</summary>
    private void SafeCancelDrop(InventoryDropResponsePacket resp, InventoryDropPacket packet, Vehicle vehicle, SimpleObject item, string reason)
    {
        var keepSlot = vehicle.FindEquippedSlot(item);
        if (keepSlot != null)
        {
            // Still equipped: cancel the drag by RE-EQUIPPING it on the client (0x203C), which also clears the
            // cursor (clean-equip path @0x813f40: byte+0x38=1 with swap coid -1 → HideDraggingItem). Do NOT send
            // a drop-response with InvType=3 (locker): @0x813730 case 3 derefs char+0xcbc, NULL away from a
            // garage → "get a programmer" + stuck cursor (M-2); at a garage it wrongly stashes it in the locker.
            SendEquipSync(vehicle, item, swappedItem: null, 0, 0);
            Logger.WriteLog(LogType.Debug,
                "DROPDIAG DROP-BRANCH SAFETY-CANCEL-EQUIPPED-REEQUIP coid={0} slot={1} reason={2}",
                packet.Coid, keepSlot, reason);
            ClearCursor();
            return;
        }

        // Off-grid held item (or one already in cargo): restore it to the grid so it is NEVER destroyed, then
        // re-ack its cell (Swap=0). The client re-adds the cursor item at that cell.
        if (vehicle.Cargo != null && !vehicle.Cargo.Contains(item) &&
            !vehicle.Cargo.Place(item, item.InventoryPositionX, item.InventoryPositionY))
            vehicle.Cargo.PlaceAuto(item);

        if (vehicle.Cargo?.Contains(item) == true)
        {
            resp.Success = true;
            resp.InvType = CargoDropInvType;
            resp.GridX = (byte)item.InventoryPositionX;
            resp.GridY = (byte)item.InventoryPositionY;
            Logger.WriteLog(LogType.Debug,
                "DROPDIAG DROP-BRANCH SAFETY-CANCEL-CARGO coid={0} cell=({1},{2}) reason={3} (restored + re-ack)",
                packet.Coid, resp.GridX, resp.GridY, reason);
        }
        else
        {
            resp.Success = false;
            Logger.WriteLog(LogType.Debug,
                "DROPDIAG DROP-BRANCH REJECT coid={0} reason={1}", packet.Coid, reason);
        }

        SendGamePacket(resp, skipOpcode: true);
        ClearCursor();
    }

    /// <summary>Diagnostic: dump the full server-side cargo grid (coid@cell) + equipped slots after an
    /// inventory mutation, to catch the swap/unequip "old item not stashed" / client-server cell desync.</summary>
    private void LogCargoState(Vehicle vehicle, string tag)
    {
        if (vehicle?.Cargo == null)
            return;
        var cargo = string.Join(", ", vehicle.Cargo.Items.Select(kv => $"{kv.Key.ObjectId?.Coid}@({kv.Value.Col},{kv.Value.Row})"));
        var equipped = string.Join(", ", System.Enum.GetValues(typeof(EquipSlot)).Cast<EquipSlot>()
            .Select(s => (slot: s, m: vehicle.GetEquipped(s)))
            .Where(x => x.m != null)
            .Select(x => $"{x.slot}={x.m.ObjectId?.Coid}"));
        Logger.WriteLog(LogType.Debug, "CARGOSTATE [{0}] equipped=[{1}] cargo=[{2}]", tag, equipped, cargo);
    }

    private void HandleInventoryEquipPacket(BinaryReader reader)
    {
        var packet = new InventoryEquipPacket();
        packet.Read(reader);

        var character = CurrentCharacter;
        var vehicle = character?.CurrentVehicle;

        if (character == null || vehicle == null)
            return;

        var item = vehicle.FindItemByCoid(packet.ItemCoid);
        if (item == null)
        {
            Logger.WriteLog(LogType.Debug, "InventoryEquip: Item {0} not found on vehicle.", packet.ItemCoid);
            return;
        }

        var slot = vehicle.InferEquipSlot(item);
        if (slot == null && item?.CloneBaseObject?.Type == CloneBaseObjectType.Vehicle)
            slot = EquipSlot.Hazard;
        if (slot == null)
        {
            Logger.WriteLog(LogType.Debug, "InventoryEquip: Cannot infer equip slot for item {0} (type {1}).",
                packet.ItemCoid, item.GetType().Name);
            return;
        }

        Logger.WriteLog(LogType.Debug, "InventoryEquip: Equipping item {0} into slot {1}", packet.ItemCoid, slot.Value);

        // Perform equip on vehicle. If a module already occupies the slot it will be swapped into cargo — but
        // ONLY if it actually fits AFTER the incoming module vacates its own cell (EquipModule removes the
        // incoming item before placing the occupant). The old code ran TryFindFreeSlot on the STILL-FULL grid,
        // which "succeeded" at (0,0) and then silently orphaned the swapped-out module when PlaceAuto failed
        // (H-3: equipping into a full cargo lost the swapped module for the session).
        byte swappedX = 0;
        byte swappedY = 0;
        var occupant = vehicle.GetEquipped(slot.Value);
        if (occupant != null && vehicle.Cargo != null)
        {
            if (!TryReserveSwapCell(vehicle, item, occupant, out var col, out var row))
            {
                Logger.WriteLog(LogType.Debug,
                    "InventoryEquip: rejecting equip of {0} into {1} — no cargo room for the swapped-out module {2}.",
                    packet.ItemCoid, slot.Value, occupant.ObjectId?.Coid ?? -1);
                return; // client only mutates on the response → sending nothing keeps client+server consistent
            }
            swappedX = (byte)col;
            swappedY = (byte)row;
        }

        var swappedItem = vehicle.EquipModule(item, slot.Value, swappedX, swappedY);
        if (swappedItem == null && vehicle.FindEquippedSlot(item) == null)
        {
            Logger.WriteLog(LogType.Debug, "InventoryEquip: EquipModule failed for item {0} slot {1}.",
                packet.ItemCoid, slot.Value);
            return;
        }

        // Send Equip response to client. [+0x18] must be the VEHICLE coid — same LookupByCoid().GetActiveVehicle()
        // gate as unequip (0x00813f87 -> 0x004bafe0): char coid -> stub returns 0 -> destroy branch (item vanishes).
        var resp = new InventoryEquipResponsePacket
        {
            ItemCoid = packet.ItemCoid,
            ItemGlobal = true, // Player objects live in the global hash
            CharCoid = vehicle.ObjectId.Coid,
            CharGlobal = vehicle.ObjectId.Global,
            IsFromSector = false, // coming from cargo
        };

        if (swappedItem != null)
        {
            resp.SwappedItemCoid = swappedItem.ObjectId.Coid;
            // MUST be false. The client's 0x203c handler (@0x813f40) uses this byte@+0x38 as "equip item is
            // from sector/global (1) vs from cargo (0)", and it ALSO gates the swapped item's fate:
            //   ==1 -> FUN_007fc270 (swapped item NOT stashed -> it VANISHES from cargo);
            //   ==0 -> CVOGInventory_AddItem(cargo, swappedItem, x, y) (swapped item stashed to cargo).
            // We equip FROM CARGO, so this is 0 -> the swapped-out module is correctly stashed. (This was the
            // "swapping in a looted turret deletes the original" bug: it was sent as 1.)
            resp.SwappedItemGlobal = false;
            resp.SwappedItemX = (byte)swappedItem.InventoryPositionX; // M-3: the cell EquipModule actually used
            resp.SwappedItemY = (byte)swappedItem.InventoryPositionY;
            resp.SwappedItemInvType = 1; // cargo
        }
        else
        {
            resp.SwappedItemCoid = -1;
            resp.SwappedItemGlobal = false;
        }

        Logger.WriteLog(LogType.Debug, "InventoryEquip: Success. Sending response: Item={0}, Swapped={1} at ({2},{3})",
            resp.ItemCoid, resp.SwappedItemCoid, swappedX, swappedY);

        SendGamePacket(resp, skipOpcode: true);
        LogCargoState(vehicle, $"after rmb-equip slot={slot}");

        _cursorItemCoid = -1;
        _cursorGrabbedFromEquipSlot = false;
    }

    private void HandleInventoryUnequipPacket(BinaryReader reader)
    {
        var packet = new InventoryUnequipPacket();
        packet.Read(reader);

        var character = CurrentCharacter;
        var vehicle = character?.CurrentVehicle;

        if (character == null || vehicle == null)
            return;

        var item = vehicle.FindItemByCoid(packet.ItemCoid);
        if (item == null)
        {
            Logger.WriteLog(LogType.Debug, "InventoryUnequip: Item {0} not found on vehicle.", packet.ItemCoid);
            return;
        }

        var slot = vehicle.FindEquippedSlot(item);
        if (slot == null)
        {
            Logger.WriteLog(LogType.Debug, "InventoryUnequip: Item {0} is not equipped.", packet.ItemCoid);
            return;
        }

        Logger.WriteLog(LogType.Debug, "InventoryUnequip: Unequipping item {0} from slot {1} -> cargo ({2},{3})",
            packet.ItemCoid, slot.Value, packet.CargoX, packet.CargoY);

        bool success;
        if (InventoryDropCoords.TryResolveCargoCell(vehicle.Cargo, item, packet.CargoX, packet.CargoY, 0,
                panelNeighborScan: true, out var col, out var row, out var decodePath))
        {
            success = vehicle.UnequipToCargo(item, col, row, allowAutoPlace: false);
            Logger.WriteLog(LogType.Debug,
                "InventoryUnequip: decode={0} resolved=({1},{2})", decodePath, col, row);
        }
        else
        {
            success = vehicle.UnequipToCargo(item, 0, 0, allowAutoPlace: true);
            Logger.WriteLog(LogType.Debug,
                "InventoryUnequip: decode-fallback auto-place (req=({0},{1}))", packet.CargoX, packet.CargoY);
        }

        if (success)
        {
            // Send Unequip response to client.
            // Ghidra (Net_HandleInventoryUnequipResponse_0x203e @0x00813bf0): the handler does
            // LookupByCoid([+0x18]).GetActiveVehicle() (vtbl+0x1d4 via 0x004bafe0). A CVOGCharacter's
            // clone-base GetActiveVehicle is a by-design stub (0x0040d330: xor eax,eax; ret) -> returns 0
            // -> destroy branch @0x00813c37 -> client AV. A CVOGVehicle's clone-base GetActiveVehicle
            // (0x00506c30) returns the vehicle -> clean cargo branch @0x00813c64 (verified live: char
            // coid 169 -> 0, vehicle coid 170 -> vehicle ptr). So [+0x18] MUST be the vehicle coid.
            var resp = new InventoryUnequipResponsePacket
            {
                ItemCoid = packet.ItemCoid,
                ItemGlobal = true,
                CharCoid = vehicle.ObjectId.Coid,
                CharGlobal = vehicle.ObjectId.Global,
                CargoX = item.InventoryPositionX, // actual server-side resolved coordinates
                CargoY = item.InventoryPositionY,
                TargetInvType = 1, // cargo
            };

            SendGamePacket(resp, skipOpcode: true);
            Logger.WriteLog(LogType.Debug, "InventoryUnequip: Success. Sent response packet. ackCell=({0},{1})", resp.CargoX, resp.CargoY);
            LogCargoState(vehicle, "after rmb-unequip");
            _cursorItemCoid = -1;
            _cursorGrabbedFromEquipSlot = false;
        }
        else
        {
            Logger.WriteLog(LogType.Debug, "InventoryUnequip: Failed to place item in cargo.");
        }
    }

    public bool DriveUnequip(Vehicle vehicle, SimpleObject module, byte cargoX, byte cargoY)
    {
        if (vehicle == null || module?.ObjectId == null)
            return false;

        if (vehicle.FindEquippedSlot(module) == null)
            return false;

        var character = CurrentCharacter;
        if (character?.ObjectId == null)
            return false;

        // Perform unequip on vehicle first to find/set the correct slot in cargo
        if (!vehicle.UnequipToCargo(module, cargoX, cargoY))
            return false;

        // [+0x18] must be the VEHICLE coid, not the character coid: the client unequip handler
        // (0x00813bf0) calls LookupByCoid([+0x18]).GetActiveVehicle(); a CVOGCharacter's clone-base
        // GetActiveVehicle is a stub returning 0 (-> destroy branch -> AV), while the CVOGVehicle's
        // returns the vehicle (-> clean cargo branch). Verified live (char 169 -> 0, vehicle 170 -> vehicle).
        var packet = new InventoryUnequipResponsePacket
        {
            ItemCoid = module.ObjectId.Coid,
            ItemGlobal = true,
            CharCoid = vehicle.ObjectId.Coid,
            CharGlobal = vehicle.ObjectId.Global,
            CargoX = module.InventoryPositionX,
            CargoY = module.InventoryPositionY,
            TargetInvType = 1, // cargo
        };

        Logger.WriteLog(LogType.Debug,
            "DriveUnequip: sending 0x203E item(coid={0},g={1}) lookupVehicle(coid={2},g={3}) -> cargo ({4},{5})",
            packet.ItemCoid, packet.ItemGlobal, packet.CharCoid, packet.CharGlobal, packet.CargoX, packet.CargoY);

        SendGamePacket(packet, skipOpcode: true);
        return true;
    }

    /// <summary>Resolve a drag target: the off-grid HELD item takes priority (it isn't in cargo/slots), then
    /// the vehicle's cargo + equipped modules. This is the machinery that lets an item be off-grid AND findable
    /// — the piece the H-1 report left unspecified.</summary>
    private SimpleObject ResolveHeldOrFind(Vehicle vehicle, long coid)
    {
        if (_heldItem != null && _heldItem.ObjectId?.Coid == coid)
            return _heldItem;
        return vehicle?.FindItemByCoid(coid);
    }

    /// <summary>Clear the on-cursor / held state after a drag resolves.</summary>
    private void ClearCursor()
    {
        _heldItem = null;
        _cursorItemCoid = -1;
        _cursorGrabbedFromEquipSlot = false;
    }

    /// <summary>Put an off-grid held item back into the grid (its old cell, else any free slot) so a grab of a
    /// different item never orphans it. No-op if nothing is held or it is already equipped / in cargo.</summary>
    private void ReturnHeldItemToGrid(Vehicle vehicle)
    {
        var held = _heldItem;
        _heldItem = null;
        if (held == null || vehicle?.Cargo == null)
            return;
        if (vehicle.Cargo.Contains(held) || vehicle.FindEquippedSlot(held) != null)
            return;
        if (!vehicle.Cargo.Place(held, held.InventoryPositionX, held.InventoryPositionY))
            vehicle.Cargo.PlaceAuto(held);
    }

    /// <summary>Held/cargo item dropped onto a HARDPOINT (drag-equip). The client fetches the equipped item
    /// from the GLOBAL list (SendEquipSync byte+0x38=1, correct because the grab removed it from client cargo)
    /// and, on an occupied slot, floats the swapped-out module on the CURSOR (ShowDraggingItem). So the server
    /// equips the held item and makes the swapped-out occupant the NEW held item (off-grid) — never stashing it
    /// in cargo — so server and client agree. No cargo-full orphan is possible (H-2): the occupant is held.</summary>
    private void HandleDropHardpointEquip(InventoryDropResponsePacket resp, InventoryDropPacket packet, Vehicle vehicle, SimpleObject item)
    {
        var slot = InferSlotFromDropSubtype(packet.InvSubtype, vehicle, item);
        if (slot == null)
        {
            SafeCancelDrop(resp, packet, vehicle, item, "HARDPOINT-EQUIP-NO-SLOT");
            return;
        }

        var swappedItem = vehicle.EquipModule(item, slot.Value, 0, 0);
        if (swappedItem == null && vehicle.FindEquippedSlot(item) == null)
        {
            SafeCancelDrop(resp, packet, vehicle, item, "HARDPOINT-EQUIP-FAILED");
            return;
        }

        // EquipModule stashes the swapped occupant into cargo; take it back off-grid so it lives on the cursor,
        // matching the client's ShowDraggingItem. (If cargo was full EquipModule couldn't place it — it's off-
        // grid already; either way it becomes the held item, never lost.)
        if (swappedItem != null && vehicle.Cargo != null && vehicle.Cargo.Contains(swappedItem))
            vehicle.Cargo.Remove(swappedItem);

        SendEquipSync(vehicle, item, swappedItem, 0, 0);
        SendDropWaitClear203b(packet.Coid);
        Logger.WriteLog(LogType.Debug,
            "DROPDIAG DROP-BRANCH HARDPOINT-EQUIP 0x203C+0x203B coid={0} slot={1} swappedToCursor={2}",
            packet.Coid, slot, swappedItem?.ObjectId?.Coid ?? -1);
        LogCargoState(vehicle, $"after drop-equip slot={slot}");

        if (swappedItem != null)
        {
            _heldItem = swappedItem;
            _cursorItemCoid = swappedItem.ObjectId?.Coid ?? -1;
            _cursorGrabbedFromEquipSlot = false;
        }
        else
        {
            ClearCursor();
        }
    }

    /// <summary>Equipped module (grabbed from its hardpoint, still in the slot server-side) dropped onto a
    /// cargo cell = LMB unequip.</summary>
    private void HandleDropUnequipToCargo(InventoryDropResponsePacket resp, InventoryDropPacket packet, Vehicle vehicle, SimpleObject item, EquipSlot equipSlot)
    {
        if (vehicle.UnequipToCargo(item, packet.Col, packet.Row, allowAutoPlace: true))
        {
            resp.Success = true;
            resp.InvType = CargoDropInvType;
            resp.GridX = (byte)item.InventoryPositionX;
            resp.GridY = (byte)item.InventoryPositionY;
            SendUnequipSync(vehicle, item, afterDropAck: true);
            SendGamePacket(resp, skipOpcode: true);
            DropDiagLog2037("UNEQUIP-to-cargo", resp, sent203e: true);
            Logger.WriteLog(LogType.Debug,
                "InventoryDrop: UNEQUIP {0} coid={1} reqCell=({2},{3}) placed=({4},{5})",
                equipSlot, packet.Coid, packet.Col, packet.Row, resp.GridX, resp.GridY);
            LogCargoState(vehicle, $"after drop-unequip {equipSlot}");
            ClearCursor();
            return;
        }

        // Cargo full — keep the module equipped rather than lose it.
        SafeCancelDrop(resp, packet, vehicle, item, "UNEQUIP-NO-ROOM");
    }

    /// <summary>Held cargo item (off-grid, on the cursor) dropped onto a cargo cell. Empty cell -> place.
    /// Single occupant -> SWAP: place the held item and make the displaced occupant the NEW held item, left
    /// OFF-GRID exactly as the client floats it on the cursor (H-1 done the way the report prescribed — the
    /// server must NOT re-place the occupant in the grid). Invalid target -> snap the held item back to its
    /// origin cell. Never destroys an item.</summary>
    private void HandleDropHeldToCargo(InventoryDropResponsePacket resp, InventoryDropPacket packet, Vehicle vehicle, SimpleObject item)
    {
        var grid = vehicle.Cargo;
        int col = packet.Col, row = packet.Row;

        if (grid.CanPlace(item, col, row))
        {
            grid.Place(item, col, row);
            resp.Success = true;
            resp.InvType = CargoDropInvType;
            resp.GridX = (byte)col;
            resp.GridY = (byte)row;
            SendGamePacket(resp, skipOpcode: true);
            DropDiagLog2037("HELD-PLACE", resp);
            ClearCursor();
            LogCargoState(vehicle, "after held-place");
            return;
        }

        var overlaps = grid.ItemsOverlapping(item, col, row);
        if (overlaps.Count == 1)
        {
            var occupant = overlaps[0];

            // RECOMBINE: dropping a stack onto a same-CBID stackable MERGES (concatenate), matching the client's
            // AddItem @0x513eb0 (occupant.Quantity += dropped.Quantity; dropped destroyed). The held item is
            // consumed, not placed. Only for a stackable same-CBID pair; anything else is a positional swap
            // (so two identical NON-stackable modules swap rather than one eating the other).
            if (item.IsStackable && occupant.CBID == item.CBID)
            {
                occupant.Quantity += item.Quantity;
                resp.Success = true;
                resp.InvType = CargoDropInvType;
                resp.GridX = (byte)col;
                resp.GridY = (byte)row;
                resp.Swap = true;
                resp.SwapCoid = occupant.ObjectId?.Coid ?? -1;
                resp.SwapGlobal = occupant.ObjectId?.Global ?? true;
                resp.SwapConcatenate = true; // byte@+0x38=1 -> client AddItem(occupant, cursor) + destroy cursor
                SendGamePacket(resp, skipOpcode: true);
                DropDiagLog2037("HELD-CONCAT", resp);
                Logger.WriteLog(LogType.Debug,
                    "InventoryDrop: HELD-CONCAT dropped={0} into stack={1} (qty now {2})",
                    item.ObjectId?.Coid ?? -1, occupant.ObjectId?.Coid ?? -1, occupant.Quantity);
                ClearCursor(); // held item merged into the occupant and consumed
                LogCargoState(vehicle, "after held-concat");
                return;
            }

            grid.Remove(occupant);        // occupant leaves the grid...
            grid.Place(item, col, row);   // ...held item takes the cell (fits now — only overlap removed)
            resp.Success = true;
            resp.InvType = CargoDropInvType;
            resp.GridX = (byte)col;
            resp.GridY = (byte)row;
            resp.Swap = true;
            resp.SwapCoid = occupant.ObjectId?.Coid ?? -1;
            resp.SwapGlobal = occupant.ObjectId?.Global ?? true;
            SendGamePacket(resp, skipOpcode: true);
            DropDiagLog2037("HELD-SWAP", resp);
            // The occupant is now the held item (off-grid), matching the client's ShowDraggingItem(occupant).
            _heldItem = occupant;
            _cursorItemCoid = occupant.ObjectId?.Coid ?? -1;
            _cursorGrabbedFromEquipSlot = false;
            LogCargoState(vehicle, "after held-swap");
            return;
        }

        // Invalid target (multi-item overlap / out of bounds): snap the held item back to its origin cell
        // (still in InventoryPositionX/Y, vacated on grab), else any free slot. Never lose it.
        if (!grid.Place(item, item.InventoryPositionX, item.InventoryPositionY))
            grid.PlaceAuto(item);
        resp.Success = true;
        resp.InvType = CargoDropInvType;
        resp.GridX = (byte)item.InventoryPositionX;
        resp.GridY = (byte)item.InventoryPositionY;
        SendGamePacket(resp, skipOpcode: true);
        DropDiagLog2037("HELD-SNAPBACK", resp);
        ClearCursor();
        LogCargoState(vehicle, "after held-snapback");
    }

    /// <summary>Find a cargo cell the swapped-out <paramref name="occupant"/> will actually fit in AFTER the
    /// incoming <paramref name="incoming"/> module vacates its own cell (EquipModule removes it before placing
    /// the occupant). Non-mutating: restores the grid before returning. False = no room, so the caller must
    /// not equip (otherwise the occupant is orphaned).</summary>
    private static bool TryReserveSwapCell(Vehicle vehicle, SimpleObject incoming, SimpleObject occupant, out int col, out int row)
    {
        col = 0;
        row = 0;
        var grid = vehicle.Cargo;
        if (grid == null)
            return false;

        var incomingInCargo = grid.TryGetPosition(incoming, out var ic, out var ir);
        if (incomingInCargo)
            grid.Remove(incoming);

        bool fits;
        // Prefer a true 1:1 positional swap: the swapped-out module takes the EXACT cell the incoming module
        // just vacated (matches retail). Only fall back to a first-free scan if it doesn't fit there (e.g. the
        // occupant's footprint is larger than the incoming's). Without this it "bounced" to an earlier free
        // slot whenever one existed (Wave 3 finding).
        if (incomingInCargo && grid.CanPlace(occupant, ic, ir))
        {
            col = ic;
            row = ir;
            fits = true;
        }
        else
        {
            fits = grid.TryFindFreeSlot(occupant, out col, out row);
        }

        if (incomingInCargo)
            grid.Place(incoming, ic, ir);

        return fits;
    }

    /// <summary>Inventory reorganize (opcode 0x204A) — see InventorySortPacket. The client reorganizes its
    /// LOCAL grid then sends this FIRE-AND-FORGET, so the server REPLICATES to stay in sync (no response).
    /// Only Collapse (0xFF) changes stack quantities / removes stacks and can desync the server — the
    /// reported data-loss bug (client showed a merged 7-stack, server still held 3). SortByType/Size merely
    /// REPOSITION items and grabs are coid-based, so their desync is harmless + self-heals — we no-op those.
    /// Collapse replicates CVOGInventory::CollapseStacks @0x572ab0: merge each stackable into the FIRST-seen
    /// same-CBID stack (fill to max, overflow keeps a remainder), delete emptied stacks. We iterate in
    /// PLACEMENT ORDER (grid.PlacementOrder = the client's InsertAtTail list) so the keeper per CBID = the
    /// client's first-in-list stack. (v255 tried grid row-major, v256 tried coid-ascending — both were
    /// proxies that broke once stacks were shuffled: the server kept a different stack than the client, so
    /// the client's grab of the merged stack 404'd and it couldn't be re-split. v258 uses the
    /// debugger-verified placement order, matching the sort tiebreak.)</summary>
    private void HandleInventorySortPacket(BinaryReader reader)
    {
        var packet = new InventorySortPacket();
        packet.Read(reader);

        var vehicle = CurrentCharacter?.CurrentVehicle;
        if (vehicle?.Cargo == null)
            return;

        if (packet.Mode != InventorySortPacket.ModeCollapse)
        {
            // Sort (mode 1 = ByType, mode 0 = BySize): the client already re-packed its grid LOCALLY, so we
            // replicate the same re-pack on the server — else a later unequip/drop auto-places an item at a
            // server-free cell that's client-occupied and the client loses it (the v256 armor-delete bug).
            SortCargo(vehicle, packet);
            return;
        }

        var before = vehicle.Cargo.Items.Count;
        var keepers = new List<SimpleObject>();   // per-CBID merge targets, in traversal order
        var toRemove = new List<SimpleObject>();

        // Snapshot in PLACEMENT ORDER (grid.PlacementOrder = the client's InsertAtTail list) so the keeper
        // per CBID = the client's FIRST-in-list keeper. (v256 used coid-ascending, a proxy that broke once
        // stacks were shuffled — coid != the client's list order after a move, so the server kept a different
        // stack than the client and the client's grab of the merged stack 404'd. Placement order is
        // debugger-verified to match the client, 2026-07-09.) Items mutate in place; Remove only after the pass.
        var ordered = vehicle.Cargo.PlacementOrder.ToList();

        foreach (var item in ordered)
        {
            if (item == null || !item.IsStackable)
                continue;

            var keeper = keepers.FirstOrDefault(k => k.CBID == item.CBID);
            if (keeper == null)
            {
                keepers.Add(item); // first stack of this CBID becomes the keeper
                continue;
            }

            var max = MaxStackSize(keeper);
            if (keeper.Quantity + item.Quantity > max)
            {
                // Overflow: fill the keeper to max; item keeps the remainder and becomes its own keeper.
                var space = max - keeper.Quantity;
                if (space > 0)
                {
                    keeper.Quantity += space;
                    item.Quantity -= space;
                }
                keepers.Add(item);
            }
            else
            {
                // Fits: full merge into the keeper; item emptied and removed.
                keeper.Quantity += item.Quantity;
                item.Quantity = 0;
                toRemove.Add(item);
            }
        }

        foreach (var r in toRemove)
            vehicle.Cargo.Remove(r);

        Logger.WriteLog(LogType.Debug,
            "INVSORT COLLAPSE page={0}: cargo {1}->{2} (merged-away {3}); keepers=[{4}]",
            packet.Page, before, vehicle.Cargo.Items.Count, toRemove.Count,
            string.Join(",", keepers.Select(k => k.ObjectId.Coid + ":" + k.Quantity)));
    }

    /// <summary>Max stack size mirroring the client (CanAddQuantity / CollapseStacks read clonebase specific
    /// +0x4ba, default 200). Matches the AutoLootItem stacking cap; the type-4 special (0x423f) is not
    /// modeled since the common stackables (junk/commodities) use the default.</summary>
    private static int MaxStackSize(SimpleObject item)
    {
        int ss = item?.CloneBaseObject?.SimpleObjectSpecific.StackSize ?? 0;
        return ss > 0 ? ss : 200;
    }

    /// <summary>Replicate the client's inventory SORT (CVOGInventory::ISortInventory @0x572730) so the
    /// server's cargo layout stays identical to the client's — required because the client sorts LOCALLY and
    /// the 0x204A packet does not carry the resulting positions, and any layout divergence makes the next
    /// unequip/drop place an item at a cell that's free on the server but occupied on the client (item loss).
    /// Comparators mirror the client: sort_inv_type @0x572f30 = (CloneBaseObjectType clonebase+0x38, then
    /// SubType specific+0x3f4); sort_inv_size @0x572fe0 = footprint area (InvSizeX*InvSizeY). Direction from
    /// the packet Flag (1=descending). TIES -> PLACEMENT ORDER (CargoGrid.PlacementOrder = the client's
    /// InsertAtTail item list; debugger-verified 2026-07-09) via a STABLE OrderBy over that list — this is
    /// the v258 fix (v257 used coid, which diverged from the client once items were moved and let later
    /// swaps eat items). Re-pack uses row-major first-fit (CargoGrid.TryFindFreeSlot), matching the client's
    /// FindAvailableInventoryPosition @0x5713a0 scan (row outer, col inner). RESIDUAL CAVEAT: for same-type
    /// weapons with DIFFERENT sub-keys (e.g. 175 vs 4445) the client compares a weapon sub-key
    /// (vtbl+0x1e0-&gt;+0x60) we approximate with SubType; IDENTICAL weapons now tie -> placement order (correct).</summary>
    private static void SortCargo(Vehicle vehicle, InventorySortPacket packet)
    {
        var grid = vehicle.Cargo;
        var desc = packet.Flag != 0;                                    // client direction toggle: 1 = descending
        var byType = packet.Mode == InventorySortPacket.ModeSortByType; // mode 1; mode 0 = by size

        int TypeKey(SimpleObject i) => i.CloneBaseObject?.CloneBaseSpecific.Type ?? 0;
        int SubKey(SimpleObject i) => i.CloneBaseObject?.SimpleObjectSpecific.SubType ?? 0;
        int AreaKey(SimpleObject i) { var (w, h) = CargoGrid.Footprint(i); return w * h; }

        // Iterate in PLACEMENT ORDER (the client's InsertAtTail list — the debugger-verified sort tiebreak)
        // and use a STABLE OrderBy, so tied items keep placement order exactly like the client's selection
        // sort. No coid tiebreak — that was the v257 bug (coid != placement order once items are moved, so
        // BySize/same-type ties diverged from the client and later swaps ate items).
        var items = grid.PlacementOrder.ToList();
        List<SimpleObject> order;
        if (byType)
            order = (desc
                ? items.OrderByDescending(TypeKey).ThenByDescending(SubKey)
                : items.OrderBy(TypeKey).ThenBy(SubKey)).ToList();
        else
            order = (desc ? items.OrderByDescending(AreaKey) : items.OrderBy(AreaKey)).ToList();

        // Re-pack: clear positions, then place each in sorted order at the first free row-major cell.
        // (Compacting can only free space, so every item that fit before fits again — no loss.)
        foreach (var i in order)
            grid.Remove(i);
        var placed = 0;
        foreach (var i in order)
            if (grid.PlaceAuto(i)) placed++;

        Logger.WriteLog(LogType.Debug,
            "INVSORT {0} dir={1} page={2}: re-packed {3}/{4} -> [{5}]",
            byType ? "ByType" : "BySize", desc ? "desc" : "asc", packet.Page, placed, order.Count,
            string.Join(",", order.Select(i => $"{i.ObjectId.Coid}@({i.InventoryPositionX},{i.InventoryPositionY})")));
    }

    /// <summary>H-4: item use (opcode 0x2045). The client only sends this for items its blueprint marks
    /// "usable" (consumables / skill items). The use EFFECT (heal/repair/buff/summon) runs through the skill
    /// system, which is not yet wired server-side — so for now we resolve the item and ACKNOWLEDGE the use
    /// (0x2046) WITHOUT consuming it, which stops the client waiting/hanging and refreshes the slot without
    /// losing the item. Applying real effects + consumption is the deliberate follow-up.</summary>
    private void HandleInventoryUseItemPacket(BinaryReader reader)
    {
        var packet = new InventoryUseItemPacket();
        packet.Read(reader);

        var vehicle = CurrentCharacter?.CurrentVehicle;
        var item = vehicle?.FindItemByCoid(packet.ItemCoid);
        if (vehicle == null || item == null)
        {
            Logger.WriteLog(LogType.Debug, "InventoryUseItem: item {0} not found on vehicle.", packet.ItemCoid);
            return;
        }

        // NewCount >= 1 -> client SetQuantity(NewCount) (item kept). NewCount < 1 -> client removes+destroys.
        // We keep the item (no effect implemented yet), so echo count 1.
        Logger.WriteLog(LogType.Debug,
            "InventoryUseItem: char={0} coid={1} cbid={2} type={3} target={4} -> ack (no effect applied yet)",
            CurrentCharacter?.Name, packet.ItemCoid, item.CBID, item.GetType().Name, packet.TargetCoid);

        SendGamePacket(new InventoryUseItemResponsePacket
        {
            ItemCoid = item.ObjectId?.Coid ?? packet.ItemCoid,
            NewCount = 1,
            Charges = 0,
        }, skipOpcode: true);
    }
}

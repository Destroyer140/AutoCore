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

        ObjectLocalScopeAlways(character.Ghost);
        ObjectLocalScopeAlways(character.CurrentVehicle.Ghost);

        // v59 experiment (send player's own char as base 0x2015) was REVERTED: it hung the client
        // on the loading screen (world-client never created — probe client=NULL), proving the local
        // player needs the 0x2016 extended data to load. So REQ#2 is NOT an opcode swap. Back to fp4u baseline.
        var charPacket = new CreateCharacterExtendedPacket();
        var vehiclePacket = new CreateVehicleExtendedPacket();

        character.WriteToPacket(charPacket);
        character.CurrentVehicle.WriteToPacket(vehiclePacket);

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
            // Original fp4u spawn: vehicle first, then the 0x2016 extended char (already vehicle-mounted).
            SendGamePacket(vehiclePacket);
            SendGamePacket(charPacket);

            // 0x206C/0x206B are gated on IsSectorStage3Complete — enable after char packet lands.
            _sectorStage3Complete = true;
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
        {
            Logger.WriteLog(LogType.Debug, $"HandleItemPickupPacket: Item {packet.ItemId.Coid} too far away (distance: {Math.Sqrt(distance):F2})");
            return;
        }

        Logger.WriteLog(LogType.Debug, $"HandleItemPickupPacket: Player {CurrentCharacter.Name} picking up item {packet.ItemId.Coid} (CBID: {simpleObject.CBID})");

        // TODO: Add item to player's inventory
        // For now, we'll just remove it from the world
        // The actual inventory system integration will need to be implemented separately

        // Save item info before removing from map
        var itemObjectId = item.ObjectId;
        var map = CurrentCharacter.Map;

        // Remove item from map (SetMap(null) handles calling LeaveMap internally)
        item.SetMap(null);

        // Broadcast destroy packet to all players in the map so they remove the item client-side
        var destroyPacket = new DestroyObjectPacket(itemObjectId);
        foreach (var character in map.Objects.Values.OfType<Character>().Where(c => c.OwningConnection != null))
        {
            character.OwningConnection.SendGamePacket(destroyPacket);
        }

        Logger.WriteLog(LogType.Debug, $"HandleItemPickupPacket: Item {packet.ItemId.Coid} removed from world");

        // TODO: Send InventoryAddItem packet to add the item to the player's inventory
    }
}

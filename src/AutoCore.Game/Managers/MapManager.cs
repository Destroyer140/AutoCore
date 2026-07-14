namespace AutoCore.Game.Managers;

using AutoCore.Game.CloneBases;
using AutoCore.Game.Entities;
using AutoCore.Game.Map;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL;
using AutoCore.Game.TNL.Ghost;
using AutoCore.Game.Npc;
using AutoCore.Utils;
using AutoCore.Utils.Memory;

public class MapManager : Singleton<MapManager>
{
    private Dictionary<int, SectorMap> SectorMaps { get; } = new();

    /// <summary>Optional map resolver for unit tests. When set, <see cref="TransferCharacterToMap"/> uses it instead of <see cref="GetMap"/>.</summary>
    internal Func<int, SectorMap> ResolveMapForTests { get; set; }

    /// <summary>When true, map transfer re-scopes ghosts but skips create packets (needs clonebase data). Production always leaves this false.</summary>
    internal bool SuppressCreatePacketsForTests { get; set; }

    public bool Initialize()
    {
        var continentObjects = AssetManager.Instance.GetContinentObjects().ToList();
        
        if (continentObjects.Count == 0)
        {
            Logger.WriteLog(LogType.Error, "No continent objects available to load maps. Continuing with no maps loaded.");
            return true;
        }

        var loadedCount = 0;
        var failedCount = 0;
        
        foreach (var continentObject in continentObjects) // TODO: only load IsPersistent maps (the others are instanceable?)
        {
            try
            {
                // TODO: preload only persistent maps?
                SetupMap(continentObject.Id);
                loadedCount++;
            }
            catch (Exception ex)
            {
                Logger.WriteLog(LogType.Error, $"Failed to setup map {continentObject.Id}: {ex.Message}");
                failedCount++;
            }
        }

        if (loadedCount > 0)
        {
            Logger.WriteLog(LogType.Initialize, $"MapManager initialized with {loadedCount} maps" + (failedCount > 0 ? $" ({failedCount} failed)" : "") + ".");
        }
        else if (failedCount > 0)
        {
            Logger.WriteLog(LogType.Error, $"MapManager failed to load any maps ({failedCount} failed). Continuing anyway.");
        }

        return true;
    }

    private void SetupMap(int continentId)
    {
        if (SectorMaps.ContainsKey(continentId))
            throw new Exception($"Map {continentId} is already setup!");

        SectorMaps[continentId] = new SectorMap(continentId);
    }

    private bool TrySetupMap(int continentId, out string error)
    {
        error = null;

        if (SectorMaps.ContainsKey(continentId))
            return true; // Already loaded

        // Check if the continent object exists in the loaded (filtered) database
        var continentObject = AssetManager.Instance.GetContinentObject(continentId);
        if (continentObject == null)
        {
            // Try to look up from wad.xml for a better error message
            var wadContinent = AssetManager.Instance.GetContinentObjectFromWad(continentId);
            if (wadContinent != null)
            {
                var mapFileName = $"{wadContinent.MapFileName}.fam";
                error = $"Map '{wadContinent.DisplayName}' (continent {continentId}) cannot be loaded - map file '{mapFileName}' not found in GLM archives";
            }
            else
            {
                error = $"Continent object {continentId} not found in database";
            }
            return false;
        }

        // Check if the map file exists
        var famFileName = $"{continentObject.MapFileName}.fam";
        if (!AssetManager.Instance.HasFileInGLMs(famFileName))
        {
            error = $"Map file '{famFileName}' not found in GLM archives for continent {continentId} ({continentObject.DisplayName})";
            return false;
        }

        try
        {
            SectorMaps[continentId] = new SectorMap(continentId);
            Logger.WriteLog(LogType.Initialize, $"MapManager: Dynamically loaded map {continentId} ({continentObject.DisplayName})");
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to load map {continentId}: {ex.Message}";
            return false;
        }
    }

    // ===== SCAR NPC-AI/ghost engine tick leaves (#14/#15) — only called under NpcEngineToggle.Enabled. =====
    /// <summary>Re-home entities that drifted grid cells since the last tick, across every loaded map.</summary>
    public void RebucketAllGrids()
    {
        foreach (var map in SectorMaps.Values)
            map.Grid.RebucketSweep();
    }

    /// <summary>Advance server-side NPC AI once per sector tick. Only maps with live players are ticked.</summary>
    public void TickNpcs(long nowMs, float deltaSeconds)
    {
        foreach (var map in SectorMaps.Values)
        {
            if (map.PlayerCount > 0)
                NpcTicker.Tick(map, nowMs, deltaSeconds);
        }
    }

    /// <summary>Force PositionMask dirty on every ghosted pathing NPC vehicle so pose keeps streaming.</summary>
    public int ForcePathVehiclePoseDirty()
    {
        var n = 0;
        foreach (var map in SectorMaps.Values)
        {
            if (map.PlayerCount <= 0)
                continue;

            foreach (var entity in map.NpcAiEntities)
            {
                if (entity is not Vehicle vehicle)
                    continue;
                if (vehicle.CoidCurrentPath <= 0 || vehicle.Ghost == null)
                    continue;
                if (vehicle.IsCorpse)
                    continue;
                if (vehicle.Ghost.GetFirstObjectRef() == null)
                    continue;

                vehicle.Ghost.SetMaskBits(GhostObject.PositionMask);
                n++;
            }
        }

        return n;
    }
    // ===== end SCAR engine tick leaves =====

    public SectorMap GetMap(int continentId)
    {
        if (SectorMaps.TryGetValue(continentId, out var sectorMap))
            return sectorMap;

        // Try to load the map dynamically
        if (TrySetupMap(continentId, out var error))
        {
            return SectorMaps[continentId];
        }

        throw new Exception($"Unknown map ({continentId}) requested! {error}");
    }

    public bool TransferCharacterToMap(Character character, int continentId)
    {
        // A transfer fired before the client's first movement = mid-entry. Its MapInfo would tear down
        // the just-created avatar (mutant-login AV @0x8C7667). Defer it until the client settles (first
        // movement), then it runs as a normal map change. See TNLConnection.ResetEntryMovementGate.
        if (character?.OwningConnection is TNLConnection conn && conn.IsSectorStage3Complete && !conn.HasMovedSinceEntry)
        {
            Logger.WriteLog(LogType.Debug, $"Deferring mid-entry map transfer: char={character.Name} -> map={continentId} until client settles (avoids the mid-entry MapInfo avatar teardown)");
            conn.DeferredEntryTransferMapId = continentId;
            return true;
        }

        try
        {
            if (!MapTransferPreconditions.TryValidate(character, out var failure))
            {
                Logger.WriteLog(LogType.Error, MapTransferPreconditions.Describe(failure));
                return false;
            }

            var connection = character.OwningConnection;

            var map = ResolveMapForTests != null ? ResolveMapForTests(continentId) : GetMap(continentId);
            if (map == null)
            {
                Logger.WriteLog(LogType.Error, $"Trying to transfer to non-existant map: {continentId}!");
                return false;
            }

            var mapInfoPacket = new MapInfoPacket();
            map.Fill(mapInfoPacket);

            // Tear down old-map ghosts first so the client does not apply creature updates against objects
            // from the previous sector while MapInfo loads the new one.
            connection.ResetGhosting();

            // Move server-side state onto the destination map BEFORE restarting ghosting so scope queries
            // (ObjectsInRange) see the new continent's entities.
            character.SetMap(map);
            character.Position = map.MapData.EntryPoint.ToVector3();
            character.Rotation = Quaternion.Default;

            character.CurrentVehicle.SetMap(map);
            character.CurrentVehicle.Position = character.Position;
            character.CurrentVehicle.Rotation = character.Rotation;

            connection.SendGamePacket(mapInfoPacket, skipOpcode: true);

            // Restart ghosting, re-scope self/vehicle, and re-send create packets. ResetGhosting alone leaves
            // Ghosting/Scoping off until this runs — and global map NPCs (MapNpcIdentity high COIDs) need the
            // create packets to render. Fixes post-transfer invisible NPCs + GhostCreature crash 0x005D262A.
            connection.ReestablishGhostingAfterMapTransfer(character, sendCreatePackets: !SuppressCreatePacketsForTests);

            Logger.WriteLog(LogType.Network,
                $"Transferred character {character.ObjectId.Coid} to map {continentId} and re-established ghosting.");

            return true;
        }
        catch (Exception ex)
        {
            Logger.WriteLog(LogType.Error, $"Failed to transfer character to map {continentId}: {ex.Message}");
            return false;
        }
    }

    public void HandleTransferRequestPacket(Character character, BinaryReader reader)
    {
        var packet = new MapTransferRequestPacket();
        packet.Read(reader);

        if (packet.Type != MapTransferType.ContinentObject)
        {
            Logger.WriteLog(LogType.Error, $"Not implemented map transfer type: {packet.Type}!");
            return;
        }

        TransferCharacterToMap(character, packet.Data);
    }

    public void HandleChangeCombatModeRequest(Character character, BinaryReader reader)
    {
        var packet = new ChangeCombatModeRequestPacket();
        packet.Read(reader);

        // TODO: Update the Character

        // Always send true as success, false isn't implemented correctly and the client doesn't update, keeping the previous values, but updates the UI
        var response = new ChangeCombatModeResponsePacket
        {
            CharacterCoid = packet.CharacterCoid,
            Mode = packet.Mode,
            Success = true
        };

        character.OwningConnection.SendGamePacket(response);
    }

    /// <summary>
    /// 0x20BB EMSG_Sector_ChangeBattleMode_Request — the player picked a Combat/Battle Mode. Store the
    /// selected mode INDEX on the character (0/1/2, or -1 to clear) and ack; the combat pipeline
    /// (<see cref="Combat.BattleModeEffect"/>) applies the effect. The client is server-authoritative here:
    /// it only self-casts the mode skill + updates its HUD after this success ack. Distinct from
    /// ChangeCombatMode (Power Distribution) above.
    /// </summary>
    public void HandleChangeBattleModeRequest(Character character, BinaryReader reader)
    {
        var packet = new ChangeBattleModeRequestPacket();
        packet.Read(reader);

        // Mode is a signed index: 0/1/2 = the class's three modes, 0xFF(-1) = clear. Ignore anything else.
        int index = (sbyte)packet.Mode;
        if (index < -1 || index > 2)
            return;

        var prevIndex = character.ActiveBattleMode;
        character.ActiveBattleMode = index;

        var response = new ChangeBattleModeResponsePacket
        {
            CharacterCoid = packet.CharacterCoid,
            Mode = packet.Mode,
            Success = true
        };

        character.OwningConnection.SendGamePacket(response);

        // Drive the client's skill-cast lifecycle. On our ack the client casts the mode skill on itself
        // (CVOGCharacter::ChangeBattleMode), which QUEUES the cast; until that queued cast is resolved,
        // the client's CanCast blocks the NEXT mode with error 6 "You're already actively using a skill!"
        // (RE 2026-07-09). The 0x2031 SkillStatusEffect handler pops the skill queue (PopSkillQueue), so
        // we send it to drain the queue after each change — the retail server did the same.
        SendBattleModeSkillEffect(character, index, prevIndex);
    }

    /// <summary>Send the 0x2031 SkillStatusEffect that resolves the client's queued battle-mode cast (so
    /// the skill queue drains and further mode switches aren't blocked). Select = apply (status 0);
    /// clear = toggle-off (status 0x11, which pops the queue directly). Caster/target = the character
    /// (a vehicle target's stat-write path is null on this client — see ChatManager /boostskill).</summary>
    private void SendBattleModeSkillEffect(Character character, int index, int prevIndex)
    {
        if (character.OwningConnection == null || character.CurrentVehicle == null)
            return;

        var casterTfid = new TFID(character.ObjectId.Coid, character.ObjectId.Global);

        if (index >= 0)
        {
            var skillId = ResolveBattleModeSkill(character, index);
            if (skillId <= 0)
                return;

            var pkt = new SkillStatusEffectPacket
            {
                SkillId = skillId,
                Level = 1,
                Duration = 3000,
                Status = 0,          // apply/success -> Skill_GenericCast pops the queue
                CooldownFlag = 1,    // catalog lookup by (skillId, level)
                Caster = casterTfid,
            };
            pkt.Targets.Add((casterTfid, 0, 0));
            character.OwningConnection.SendGamePacket(pkt);
        }
        else
        {
            // Clear to neutral: toggle-off status pops the local skill queue directly and cancels the
            // previously-active mode skill client-side.
            var skillId = prevIndex >= 0 ? ResolveBattleModeSkill(character, prevIndex) : 0;

            var pkt = new SkillStatusEffectPacket
            {
                SkillId = skillId,
                Level = 1,
                Status = 0x11,       // toggle-off -> direct PopSkillQueue on the local player
                CooldownFlag = 1,
                Caster = casterTfid,
            };
            pkt.Targets.Add((casterTfid, 0, 0));
            character.OwningConnection.SendGamePacket(pkt);
        }
    }

    /// <summary>Resolve the CBID of the character's Nth battle-mode skill (index 0/1/2) from its
    /// (race, class) tConfigNewCharacters row (IDSkillBattleMode1/2/3).</summary>
    private static int ResolveBattleModeSkill(Character character, int index)
    {
        if (character.CloneBaseObject is not CloneBaseCharacter cb)
            return 0;

        var race = cb.CharacterSpecific.Race;
        var cls = cb.CharacterSpecific.Class;
        var cfg = AssetManager.Instance.GetConfigNewCharacterFor(race, cls)
                  ?? AssetManager.Instance.GetConfigNewCharacterFallback(race, cls);
        if (cfg == null)
            return 0;

        return index switch
        {
            0 => (int)cfg.SkillBattleMode1,
            1 => (int)cfg.SkillBattleMode2,
            2 => (int)cfg.SkillBattleMode3,
            _ => 0,
        };
    }
}

namespace AutoCore.Game.Managers;

using System.Linq;
using System.Text;
using AutoCore.Database.World.Models;
using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Packets.Global;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL;
using AutoCore.Utils;
using AutoCore.Utils.Memory;

public class ChatManager : Singleton<ChatManager>
{
    /// <summary>
    /// Delivers a private message to <paramref name="target"/> when online.
    /// Returns false when the target is missing or has no <see cref="Character.OwningConnection"/> (SS-04).
    /// Extracted for unit testing without full chat packet / ObjectManager plumbing.
    /// </summary>
    public static bool TryDeliverPrivateMessage(Character target, Action deliver)
    {
        if (target?.OwningConnection == null)
            return false;

        deliver?.Invoke();
        return true;
    }

    public void HandleChatPacket(TNLConnection connection, BinaryReader reader)
    {
        var packet = new ChatPacket();
        packet.Read(reader);

        if (packet.Message.StartsWith('/'))
        {
            HandleChatCommand(connection, packet.Message, useGlobalChat: true);
            return;
        }

        switch (packet.ChatType)
        {
            case ChatType.ConvoyMessage:
                ConvoyManager.Instance.BroadcastPacket(connection.CurrentCharacter, packet);
                break;

            case ChatType.ClanMessage:
                ClanManager.Instance.BroadcastPacket(connection.CurrentCharacter, packet);
                break;

            case ChatType.PrivateMessage:
                var target = ObjectManager.Instance.GetCharacterByName(packet.PrivateRecipientName);
                if (target == null)
                    break;

                connection.SendGamePacket(packet);
                TryDeliverPrivateMessage(target, () => target.OwningConnection.SendGamePacket(packet));
                break;

            default:
                Logger.WriteLog(LogType.Error, $"Unhandled ChatType {packet.ChatType} in HandleChat!");
                break;
        }

        // TODO: later: handle chat commands and send the chat packet to the proper recipient(s)
    }

    public void HandleBroadcastPacket(TNLConnection connection, BinaryReader reader)
    {
        var packet = new BroadcastPacket();
        packet.Read(reader);

        if (packet.Message.StartsWith('/'))
        {
            HandleChatCommand(connection, packet.Message, useGlobalChat: false);
            return;
        }

        connection.SendGamePacket(packet);

        // TODO: later: handle chat commands and send the chat packet to the proper recipient(s)
    }

    private void HandleChatCommand(TNLConnection connection, string command, bool useGlobalChat)
    {
        Logger.WriteLog(LogType.Debug, $"Conn {connection.Account.Name} sent chat command: {command}");

        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var respPacket = new BroadcastPacket
        {
            IsGM = false,
            Sender = "System",
            ChatType = ChatType.SystemMessage,
            Message = ""
        };

        var character = connection.CurrentCharacter;

        // FULL stat snapshot from the persistent block (see Character.BuildStatsPacket). Every stat
        // command sends this, not a partial packet, so setting one field never clobbers the others.
        CharacterLevelPacket StatsPacket() => character.BuildStatsPacket();

        // Resolve a continent id to its DisplayName (R4 continent-unlock test commands).
        string ContinentName(int id)
        {
            var co = AssetManager.Instance.GetContinentObjects().FirstOrDefault(c => c.Id == id);
            return co != null ? $"'{co.DisplayName}'" : "<unknown continent>";
        }

        switch (parts[0])
        {
            case "/gmhelp":
            case "/help":
            case "/commands":
                respPacket.Message =
                    "Cmds: /loot <cbid>, /finditem <name>, /getcbid, /getNearbyCBIDs, /nearby, /maps, /warp <map>, /coords, " +
                    "/kill, /damage <n>, /destroy, /opengate, /destroygate, /xp <n>, /level <n>, /currency, " +
                    "/mana, /tech, /combat, /theory, /perception, /attrpoints, /skillpoints, /research, " +
                    "/allstats [n], /boost, /conetest, /unequip [x y], /paddump, /sd <type> <amount>, /pools, /setpool <pool> <n>, " +
                    "/contstate, /contunlock <id>, /contrelock <id>, /missionguard <missionId> <npcCbid>, " +
                    "/finalexamcar on|off";
                break;

            case "/finalexamcar":
                // Runtime toggle for the map-707 Final Exam (3037) template-vehicle car spawn (Gunny's car #580).
                // Default OFF (crash-prone new spawn subsystem, per v265 precedent); flip ON to live-test.
                if (parts.Length >= 2 && (parts[1] == "on" || parts[1] == "off"))
                    Mission.Map707FinalExam.Enabled = parts[1] == "on";
                respPacket.Message =
                    $"Final Exam template-car spawn: {(Mission.Map707FinalExam.Enabled ? "ON" : "OFF")}. " +
                    "Usage: /finalexamcar on|off (then accept Final Exam + drive up to Gunny).";
                break;

            case "/loot":
                if (parts.Length < 2 || !int.TryParse(parts[1], out var cbid))
                {
                    respPacket.Message = "Invalid loot command! Usage: /loot <cbid>";
                    break;
                }

                // Deliver via the real loot path (v200): CreateSimpleObject(global) + InventoryAddItem(0x2047)
                // + server-side cargo tracking, so the item is fully interactive (grab/equip/drop). Lets us
                // spawn any item by CBID for inventory/equip testing without hunting for drops.
                respPacket.Message = LootManager.Instance.AutoLootItem(cbid, character)
                    ? $"Delivered CBID {cbid} to your cargo."
                    : $"Failed to deliver CBID {cbid} (bad cbid, no cargo space, or not in a vehicle).";
                break;

            case "/finditem":
            case "/find":
                if (parts.Length < 2)
                {
                    respPacket.Message = "Usage: /finditem <name substring>  (searches clonebase UniqueNames, e.g. 'shield', 'tur_sm', 'nuke')";
                    break;
                }

                // Search all loaded clonebases by UniqueName substring (case-insensitive) so any item can be
                // found for /loot without knowing its CBID. Matches the internal UniqueName (e.g.
                // "weap_a_tur_sm_3pack_incindiary_LC5"), not the localized display name.
                var findQuery = string.Join(" ", parts.Skip(1)).Trim();
                var findMatches = new List<(int Cbid, string Name, string Type)>();
                foreach (var kv in AssetManager.Instance.GetAllCloneBases())
                {
                    var name = kv.Value?.CloneBaseSpecific.UniqueName; // CloneBaseSpecific is a struct — one ?. suffices
                    if (name != null && name.Contains(findQuery, System.StringComparison.OrdinalIgnoreCase))
                        findMatches.Add((kv.Key, name, kv.Value.Type.ToString()));
                }
                findMatches.Sort((a, b) => a.Name.Length != b.Name.Length
                    ? a.Name.Length.CompareTo(b.Name.Length) // shorter name = closer match
                    : a.Cbid.CompareTo(b.Cbid));

                if (findMatches.Count == 0)
                {
                    respPacket.Message = $"No items match '{findQuery}'.";
                    break;
                }

                var findSb = new System.Text.StringBuilder();
                findSb.Append($"Items matching '{findQuery}' ({findMatches.Count}):\n");
                var findShow = Math.Min(findMatches.Count, 25);
                for (int i = 0; i < findShow; i++)
                    findSb.Append($"  CBID {findMatches[i].Cbid}: {findMatches[i].Name} ({findMatches[i].Type})\n");
                if (findMatches.Count > findShow)
                    findSb.Append($"  ... and {findMatches.Count - findShow} more (refine the search).");
                respPacket.Message = findSb.ToString().TrimEnd();
                break;

            case "/getcbid":
                if (character?.CurrentVehicle == null)
                {
                    respPacket.Message = "You are not in a vehicle!";
                    break;
                }

                var vehicleCBID = character.CurrentVehicle.CBID;
                if (vehicleCBID == -1)
                {
                    respPacket.Message = "Unable to get vehicle CBID (vehicle not properly loaded)!";
                    break;
                }

                respPacket.Message = $"Your current vehicle CBID: {vehicleCBID}";
                break;

            case "/getNearbyCBIDs":
                if (character?.CurrentVehicle == null)
                {
                    respPacket.Message = "You are not in a vehicle!";
                    break;
                }

                if (character.Map == null)
                {
                    respPacket.Message = "You are not in a map!";
                    break;
                }

                // Parse optional distance parameter (default 50 units)
                float maxDistance = 50.0f;
                if (parts.Length >= 2 && float.TryParse(parts[1], out var distance))
                {
                    maxDistance = distance;
                }

                var characterPosition = character.CurrentVehicle.Position;
                var nearbyObjects = new List<(int CBID, string Type, float Distance)>();

                CoordsLogger.Log($"GETNEARBYCBIDS: center=({characterPosition.X:F1},{characterPosition.Y:F1},{characterPosition.Z:F1}) maxDist={maxDistance:F0}");
                foreach (var kvp in character.Map.Objects)
                {
                    var obj = kvp.Value;
                    if (obj == null || obj == character || obj == character.CurrentVehicle)
                        continue;

                    var distanceSq = characterPosition.DistSq(obj.Position);
                    var distanceValue = (float)Math.Sqrt(distanceSq);

                    if (distanceValue <= maxDistance)
                    {
                        var objCBID = obj.CBID;
                        var objType = obj.GetType().Name;
                        nearbyObjects.Add((objCBID, objType, distanceValue));
                        CoordsLogger.Log($"GETNEARBYCBIDS:   coid={kvp.Key.Coid} cbid={objCBID} dist={distanceValue:F1} type={objType} faction={obj.Faction} hp={obj.GetCurrentHP()}/{obj.GetMaximumHP()} invinc={obj.IsInvincible}");
                    }
                }

                if (nearbyObjects.Count == 0)
                {
                    respPacket.Message = $"No objects found within {maxDistance} units.";
                }
                else
                {
                    // Sort by distance
                    nearbyObjects.Sort((a, b) => a.Distance.CompareTo(b.Distance));

                    // Format the message
                    var cbidList = new System.Text.StringBuilder();
                    cbidList.Append($"Nearby objects ({nearbyObjects.Count} within {maxDistance} units):\n");

                    // Limit to first 20 to avoid message length issues
                    var displayCount = Math.Min(nearbyObjects.Count, 20);
                    for (int i = 0; i < displayCount; i++)
                    {
                        var (objCBID, type, dist) = nearbyObjects[i];
                        cbidList.Append($"  CBID: {objCBID} ({type}) - {dist:F1} units away\n");
                    }

                    if (nearbyObjects.Count > 20)
                    {
                        cbidList.Append($"  ... and {nearbyObjects.Count - 20} more");
                    }

                    respPacket.Message = cbidList.ToString().TrimEnd();
                }
                break;

            case "/maps":
                if (character?.Map == null)
                {
                    respPacket.Message = "You are not in a map!";
                    break;
                }

                var currentMapId = character.Map.ContinentId;
                var allMaps = AssetManager.Instance.GetContinentObjects().OrderBy(m => m.Id).ToList();

                var mapList = new System.Text.StringBuilder();
                mapList.Append($"Current Map ID: {currentMapId}\n");
                
                if (allMaps.Count > 0)
                {
                    mapList.Append($"\nAll Available Maps ({allMaps.Count} total):\n");
                    
                    foreach (var map in allMaps)
                    {
                        var isCurrent = map.Id == currentMapId ? " [CURRENT]" : "";
                        var mapType = "";
                        if (map.IsTown) mapType = " [Town]";
                        else if (map.IsArena) mapType = " [Arena]";
                        
                        var displayName = string.IsNullOrWhiteSpace(map.DisplayName) ? "Unnamed" : map.DisplayName;
                        mapList.Append($"  ID: {map.Id} - {displayName}{mapType}{isCurrent}\n");
                    }
                }
                else
                {
                    mapList.Append("\nNo maps available.");
                }

                respPacket.Message = mapList.ToString().TrimEnd();
                break;

            case "/boost":
            case "/boostskill":
            {
                // Boost-pad RE test: push a 0x2031 SkillStatusEffect at the player's own vehicle so
                // the client applies the skill's status effects locally (speed buff candidates:
                // 973/2687-2691/3010 elem-0x2d family, 2048 Afterburner elem-0x2b driving mods).
                // Usage: /boost <skillId> [level=1] [dur=3000] [flag=1] [caster: char|veh|vehg]
                //  dur  (pkt+0x10) MUST be >=1 for a LASTING effect (0 => instant, no visible buff).
                //  flag (pkt+0x38) 1 => global-catalog lookup at the packet level (player need not own
                //       the skill); 0 => caster's own skill list (adds at level 0, may fail).
                //  caster must RESOLVE on the client (client+0xd34) AND is treated as a CHARACTER
                //       (skill list, vtbls) => default char; veh/vehg for sweeping resolve behavior.
                if (character?.Map == null || character.CurrentVehicle == null)
                {
                    respPacket.Message = "You need to be in a map with a vehicle!";
                    break;
                }

                if (parts.Length < 2 || !int.TryParse(parts[1], out var boostSkillId))
                {
                    respPacket.Message = "Usage: /boost <skillId> [level=1] [dur=3000] [flag=1] [caster: char|veh|vehg] [target: char|veh|vehg] [ceiling=1000]";
                    break;
                }

                ushort boostLevel = 1;
                if (parts.Length >= 3 && ushort.TryParse(parts[2], out var parsedLevel) && parsedLevel > 0)
                    boostLevel = parsedLevel;

                var boostDur = 3000;
                if (parts.Length >= 4 && int.TryParse(parts[3], out var parsedDur))
                    boostDur = parsedDur;

                byte boostFlag = 1;
                if (parts.Length >= 5 && byte.TryParse(parts[4], out var parsedFlag))
                    boostFlag = parsedFlag;

                var casterMode = parts.Length >= 6 ? parts[5].ToLowerInvariant() : "char";
                // TARGET default = char (live-debug 2026-07-03: ApplyStatusEffects resolves the
                // vehicle for stat writes via target.vtbl+0x214, which on a VEHICLE follows veh+0xac
                // (owning char) — NULL on the AutoCore client => write skipped. On a CHARACTER it
                // returns the char's vehicle directly. So the effect must target the character.)
                var targetMode = parts.Length >= 7 ? parts[6].ToLowerInvariant() : "char";
                // Boost CEILING (Wave-6 RE, verified): the 0x2031 handler sets veh+0x12e (boost ceiling)
                // = target entry aux field (+0x12). SetBoostLevel clamps the boost level (veh+0x12c) to
                // [0, veh+0x12e]. We sent aux=0 => ceiling 0 => boost clamped to 0 (the "+10%" was UI-only,
                // no real speed). For fc<=1 skills (973=0.1, 3010=0.18) the actual boost = ceiling * fc,
                // so the ceiling IS the magnitude lever. Default 1000; tune for the launch feel.
                ushort boostCeiling = 1000;
                if (parts.Length >= 8 && ushort.TryParse(parts[7], out var parsedCeiling))
                    boostCeiling = parsedCeiling;
                var vehicleCoid = character.CurrentVehicle.ObjectId.Coid;
                var charTfid = new TFID(character.ObjectId.Coid, character.ObjectId.Global);
                var casterTfid = casterMode switch
                {
                    "veh" => new TFID(vehicleCoid, false),
                    "vehg" => new TFID(vehicleCoid, true),
                    _ => charTfid,
                };
                var targetTfid = targetMode switch
                {
                    "veh" => new TFID(vehicleCoid, false),
                    "vehg" => new TFID(vehicleCoid, true),
                    _ => charTfid,
                };

                var skillPacket = new SkillStatusEffectPacket
                {
                    SkillId = boostSkillId,
                    Level = boostLevel,
                    Duration = boostDur,
                    CooldownFlag = boostFlag,
                    Caster = casterTfid,
                };
                skillPacket.Targets.Add((targetTfid, 0, boostCeiling)); // aux = boost ceiling (veh+0x12e)

                connection.SendGamePacket(skillPacket);
                Logger.WriteLog(LogType.Debug,
                    "BOOSTSKILL: sent 0x2031 skillId={0} level={1} dur={2} flag={3} caster={4}(coid={5},g={6}) target={7}(coid={8},g={9})",
                    boostSkillId, boostLevel, boostDur, boostFlag, casterMode, casterTfid.Coid, casterTfid.Global,
                    targetMode, targetTfid.Coid, targetTfid.Global);
                respPacket.Message = $"Sent skill {boostSkillId} L{boostLevel} dur={boostDur} flag={boostFlag} caster={casterMode} target={targetMode} ceiling={boostCeiling}. Watch the speedo!";
                break;
            }

            case "/paddump":
            {
                // Relation-based dump of the boost-pad graph in the current map: every Boost reaction
                // (name + vars + referenced objects), the trigger volume(s) that fire it (name +
                // location), and the graphics objects sitting on that spot (clonebase UniqueName + Type
                // + FX + tooltip = the pad's identity). Anchored from the console line
                // "Boost reaction 18042 ... (pad var[219]=48)".
                var md = character?.Map?.MapData;
                if (md == null)
                {
                    respPacket.Message = "No map data!";
                    break;
                }

                var templates = md.Templates;
                var boostReactions = templates.Values.OfType<ReactionTemplate>()
                    .Where(r => r.ReactionType == ReactionType.Boost).ToList();

                var sb = new StringBuilder();
                sb.AppendLine($"[PADDUMP] map={character.Map.ContinentId} templates={templates.Count} boostReactions={boostReactions.Count}");

                foreach (var r in boostReactions)
                {
                    var rcb = AssetManager.Instance.GetCloneBase(r.CBID);
                    sb.AppendLine($"[PADDUMP] BoostReaction coid={r.COID} cbid={r.CBID} clone='{rcb?.CloneBaseSpecific.UniqueName}' name='{r.Name}' " +
                                  $"var1={r.GenericVar1} var2={r.GenericVar2} var3={r.GenericVar3} objs=[{string.Join(",", r.Objects)}] conds={r.Conditions.Count}");

                    foreach (var oc in r.Objects)
                    {
                        if (!templates.TryGetValue(oc, out var ot))
                            continue;
                        var ocb = AssetManager.Instance.GetCloneBase(ot.CBID);
                        sb.AppendLine($"[PADDUMP]   RefObj coid={oc} cbid={ot.CBID} type={ocb?.Type} clone='{ocb?.CloneBaseSpecific.UniqueName}'");
                    }

                    foreach (var t in templates.Values.OfType<TriggerTemplate>().Where(tt => tt.Reactions.Contains(r.COID)))
                    {
                        sb.AppendLine($"[PADDUMP]   Trigger coid={t.COID} cbid={t.CBID} name='{t.Name}' " +
                                      $"loc=({t.Location.X:0.#},{t.Location.Y:0.#},{t.Location.Z:0.#}) scale={t.Scale} doColl={t.DoCollision} triggerId={t.TriggerId}");

                        foreach (var g in templates.Values.OfType<GraphicsObjectTemplate>().Where(gg => gg is not TriggerTemplate))
                        {
                            var dx = g.Location.X - t.Location.X;
                            var dz = g.Location.Z - t.Location.Z;
                            var d2 = dx * dx + dz * dz;
                            if (d2 > 25f * 25f)
                                continue;
                            var gcb = AssetManager.Instance.GetCloneBase(g.CBID);
                            sb.AppendLine($"[PADDUMP]     NearObj coid={g.COID} cbid={g.CBID} type={gcb?.Type} clone='{gcb?.CloneBaseSpecific.UniqueName}' " +
                                          $"fx='{g.FxCreateExtraName}' tip='{g.ToolTip}' dist={System.Math.Sqrt(d2):0.#} loc=({g.Location.X:0.#},{g.Location.Z:0.#})");
                        }
                    }
                }

                Logger.WriteLog(LogType.Debug, sb.ToString());
                respPacket.Message = $"Dumped {boostReactions.Count} Boost reaction(s) + triggers + nearby objects to the auth console.";
                break;
            }

            case "/warp":
                if (character?.Map == null)
                {
                    respPacket.Message = "You are not in a map!";
                    break;
                }

                if (parts.Length < 2)
                {
                    respPacket.Message = "Invalid warp command! Usage: /warp <mapid>";
                    break;
                }

                if (!int.TryParse(parts[1], out var targetMapId))
                {
                    respPacket.Message = $"Invalid map ID: {parts[1]}. Map ID must be a number.";
                    break;
                }

                // Check if map exists
                var targetMap = AssetManager.Instance.GetContinentObject(targetMapId);
                if (targetMap == null)
                {
                    respPacket.Message = $"Map ID {targetMapId} does not exist. Use /maps to see available maps.";
                    break;
                }

                // Check if we're already on that map
                if (character.Map.ContinentId == targetMapId)
                {
                    respPacket.Message = $"You are already on map {targetMapId}!";
                    break;
                }

                // Attempt to transfer
                var transferSuccess = MapManager.Instance.TransferCharacterToMap(character, targetMapId);
                if (transferSuccess)
                {
                    var mapName = string.IsNullOrWhiteSpace(targetMap.DisplayName) ? "Unnamed" : targetMap.DisplayName;
                    respPacket.Message = $"Warped to map {targetMapId} ({mapName})";
                }
                else
                {
                    respPacket.Message = $"Failed to warp to map {targetMapId}. The map may not be loaded or available.";
                }
                break;

            case "/kill":
            case "/damage":
            case "/dmg":
                if (character?.CurrentVehicle == null)
                {
                    respPacket.Message = "You are not in a vehicle!";
                    break;
                }

                var vehicle = character.CurrentVehicle;
                if (vehicle.Target == null)
                {
                    respPacket.Message = "You have no target! (face a target so it becomes your current target)";
                    break;
                }

                Logger.WriteLog(LogType.Debug,
                    "/damage: target {0}#{1} HP={2}/{3} invincible={4} corpse={5} faction={6} teamFaction={7}",
                    vehicle.Target.GetType().Name, vehicle.Target.ObjectId.Coid,
                    vehicle.Target.GetCurrentHP(), vehicle.Target.GetMaximumHP(),
                    vehicle.Target.IsInvincible, vehicle.Target.IsCorpse,
                    vehicle.Target.Faction, vehicle.Target.GetBareTeamFaction());

                var target = vehicle.Target;
                if (target.IsCorpse || target.IsInvincible)
                {
                    respPacket.Message = "Cannot damage target (corpse or invincible)!";
                    break;
                }

                // Deal 10000 damage
                const int killDamage = 10000;
                var actualDamage = target.TakeDamage(killDamage);

                // Mission "destroy" targets (GraphicsObjects) take no normal damage — route through the
                // Kill-objective credit (same path as weapon fire) so /kill can complete the destroy step.
                if (actualDamage <= 0 &&
                    NpcInteractHandler.TryCreditKillObjectiveTarget(connection, character, target))
                {
                    target.SetMurderer(character.CurrentVehicle ?? (ClonedObjectBase)character);
                    target.OnDeath(DeathType.Silent);
                    connection.SendGamePacket(new DestroyObjectPacket(target.ObjectId));
                    respPacket.Message = $"Destroyed mission target {target.GetType().Name}#{target.ObjectId.Coid} (kill-objective credited)";
                    break;
                }

                // Send damage packet to show the damage
                try
                {
                    connection.SendGamePacket(new DamagePacket
                    {
                        Attacker = vehicle.ObjectId,
                        Target = target.ObjectId,
                        Damage = (short)System.Math.Clamp(actualDamage, 1, (int)short.MaxValue)
                    }, skipOpcode: true);
                }
                catch (System.Exception ex)
                {
                    Logger.WriteLog(LogType.Error, $"Failed to send damage packet: {ex.Message}");
                }

                // Check if target died
                if (target.GetCurrentHP() <= 0)
                {
                    // Set the murderer for loot attribution
                    target.SetMurderer(character.CurrentVehicle ?? (ClonedObjectBase)character);
                    target.OnDeath(DeathType.Silent);
                    respPacket.Message = $"Killed {target.GetType().Name}#{target.ObjectId.Coid} with {actualDamage} damage!";
                }
                else
                {
                    respPacket.Message = $"Dealt {actualDamage} damage to {target.GetType().Name}#{target.ObjectId.Coid} (HP: {target.GetCurrentHP()}/{target.GetMaximumHP()})";
                }
                break;

            case "/sd":
            case "/selfdamage":
            {
                // Self-damage TEST tool: apply <amount> of <type> to YOUR OWN vehicle, routed through the
                // same per-type armor/resistance mitigation as weapon fire (NOT a raw HP subtract). Lets us
                // measure resist buffs, resistance modules, and (later) the Commando +defense / power
                // last-stand against a known input. Damage order (client): armor/resist -> shield -> power
                // last-stand -> HP; only the resist->HP stages exist server-side today.
                if (character?.CurrentVehicle == null)
                {
                    respPacket.Message = "You are not in a vehicle!";
                    break;
                }
                if (parts.Length < 3)
                {
                    respPacket.Message = "Usage: /sd <type> <amount>  — type = physical|fire|ice|corrosion|spirit|energy (or 0-5). Routes through your resistances into HP.";
                    break;
                }
                var sdType = ParseDamageType(parts[1]);
                if (sdType < 0)
                {
                    respPacket.Message = $"Unknown damage type '{parts[1]}'. Use physical/fire/ice/corrosion/spirit/energy (or 0-5).";
                    break;
                }
                if (!int.TryParse(parts[2], out var sdAmount) || sdAmount <= 0)
                {
                    respPacket.Message = "Amount must be a positive integer.";
                    break;
                }

                var sdVeh = character.CurrentVehicle;
                var sdResistArr = sdVeh.Armor?.CloneBaseArmor?.ArmorSpecific?.Resistances?.Damage;
                var sdResistVal = (sdResistArr != null && sdType < sdResistArr.Length) ? sdResistArr[sdType] : (short)0;
                var sdShieldBefore = sdVeh.Shield;
                var sdHpBefore = sdVeh.GetCurrentHP();
                var sdHpMax = sdVeh.GetMaximumHP();

                // Route through the SAME mitigation as weapon fire. Theory=0 => raw resistance (no penetration),
                // so /sd shows the target's unmodified per-type mitigation. TakeDamage then soaks shield -> HP.
                var sdMitigated = Combat.DamageCalculator.ComputeFixed(sdVeh, sdAmount, sdType, new System.Random());

                // Safety clamp (no self-death flow yet): allow depleting shield + bringing HP to 1, no further.
                var sdToApply = System.Math.Min(sdMitigated, sdShieldBefore + System.Math.Max(0, sdHpBefore - 1));
                var sdApplied = sdToApply > 0 ? sdVeh.TakeDamage(sdToApply) : 0; // shield soaks first, then HP
                var sdShieldAfter = sdVeh.Shield;
                var sdHpAfter = sdVeh.GetCurrentHP();

                if (sdApplied > 0)
                {
                    try
                    {
                        connection.SendGamePacket(new DamagePacket
                        {
                            Attacker = sdVeh.ObjectId,
                            Target = sdVeh.ObjectId,
                            Damage = (short)System.Math.Clamp(sdApplied, 1, (int)short.MaxValue)
                        }, skipOpcode: true);
                    }
                    catch { }
                }

                respPacket.Message =
                    $"/sd {DamageTypeName(sdType)} {sdAmount} -> {sdMitigated} after resist (resist[{sdType}]={sdResistVal}) -> shield {sdShieldBefore}->{sdShieldAfter}/{sdVeh.MaxShield}, HP {sdHpBefore}->{sdHpAfter}/{sdHpMax}"
                    + (sdMitigated > sdToApply ? $"  [clamped {sdMitigated - sdToApply}: kept HP>=1]" : "");
                break;
            }

            case "/pools":
            {
                var pv = character?.CurrentVehicle;
                if (pv == null) { respPacket.Message = "You are not in a vehicle!"; break; }
                respPacket.Message = $"Pools: HP {pv.GetCurrentHP()}/{pv.GetMaximumHP()}, Shield {pv.Shield}/{pv.MaxShield}, Power {pv.Power}/{pv.MaxPower}, Heat {pv.Heat}/{pv.MaxHeat}";
                break;
            }

            case "/setpool":
            {
                // Test helper: set a pool's current value (e.g. `/setpool power 5` to watch it regen).
                var spv = character?.CurrentVehicle;
                if (spv == null) { respPacket.Message = "You are not in a vehicle!"; break; }
                if (parts.Length < 3 || !int.TryParse(parts[2], out var spVal) || spVal < 0)
                {
                    respPacket.Message = "Usage: /setpool <shield|power|heat> <value>";
                    break;
                }
                var spOk = true;
                switch (parts[1].ToLowerInvariant())
                {
                    case "shield": spv.SetShield(spVal); break;
                    case "power": spv.SetPower(spVal); break;
                    case "heat": spv.SetHeat(spVal); break;
                    default: spOk = false; break;
                }
                respPacket.Message = spOk
                    ? $"Pools: HP {spv.GetCurrentHP()}/{spv.GetMaximumHP()}, Shield {spv.Shield}/{spv.MaxShield}, Power {spv.Power}/{spv.MaxPower}, Heat {spv.Heat}/{spv.MaxHeat}"
                    : "Pool must be shield/power/heat.";
                break;
            }

            case "/xp":
            case "/experience":
                if (parts.Length < 2)
                {
                    respPacket.Message = "Invalid XP command! Usage: /xp <amount>";
                    break;
                }

                if (!int.TryParse(parts[1], out var xpAmount))
                {
                    respPacket.Message = $"Invalid XP amount: {parts[1]}. Must be a number.";
                    break;
                }

                try
                {
                    character.Stats.Experience = xpAmount;
                    character.SaveStats();
                    connection.SendGamePacket(StatsPacket());
                    respPacket.Message = $"Set Experience to {xpAmount}!";
                }
                catch (System.Exception ex)
                {
                    Logger.WriteLog(LogType.Error, $"Failed to send XP packet: {ex.Message}");
                    respPacket.Message = $"Failed to set XP: {ex.Message}";
                }
                break;

            case "/level":
                if (parts.Length < 2)
                {
                    respPacket.Message = "Invalid level command! Usage: /level <level>";
                    break;
                }

                if (!byte.TryParse(parts[1], out var level) || level < 1 || level > 255)
                {
                    respPacket.Message = $"Invalid level: {parts[1]}. Must be a number between 1 and 255.";
                    break;
                }

                try
                {
                    character.SetLevel(level);
                    connection.SendGamePacket(StatsPacket());
                    respPacket.Message = $"Set level to {level}!";
                }
                catch (System.Exception ex)
                {
                    Logger.WriteLog(LogType.Error, $"Failed to send level packet: {ex.Message}");
                    respPacket.Message = $"Failed to set level: {ex.Message}";
                }
                break;

            case "/currency":
                if (parts.Length < 5)
                {
                    respPacket.Message = "Invalid currency command! Usage: /currency <globes> <bars> <scrip> <clink>";
                    break;
                }

                if (!long.TryParse(parts[1], out var globes) || !int.TryParse(parts[2], out var bars) || 
                    !int.TryParse(parts[3], out var scrip) || !int.TryParse(parts[4], out var clink))
                {
                    respPacket.Message = "Invalid currency values! All values must be numbers.";
                    break;
                }

                try
                {
                    character.Stats.Currency = CharacterLevelPacket.BuildCurrency(globes, bars, scrip, clink);
                    character.SaveStats();
                    connection.SendGamePacket(StatsPacket());
                    respPacket.Message = $"Set currency to {globes} Globes, {bars} Bars, {scrip} Scrip, {clink} Clink!";
                }
                catch (System.Exception ex)
                {
                    Logger.WriteLog(LogType.Error, $"Failed to send currency packet: {ex.Message}");
                    respPacket.Message = $"Failed to set currency: {ex.Message}";
                }
                break;

            case "/mana":
                if (parts.Length < 2)
                {
                    respPacket.Message = "Invalid mana command! Usage: /mana <current> [max]";
                    break;
                }

                if (!short.TryParse(parts[1], out var currentMana))
                {
                    respPacket.Message = $"Invalid current mana: {parts[1]}. Must be a number.";
                    break;
                }

                short maxMana = currentMana;
                if (parts.Length >= 3 && !short.TryParse(parts[2], out maxMana))
                {
                    respPacket.Message = $"Invalid max mana: {parts[2]}. Must be a number.";
                    break;
                }

                try
                {
                    character.Stats.CurrentMana = currentMana;
                    character.Stats.MaxMana = maxMana;
                    character.SaveStats();
                    connection.SendGamePacket(StatsPacket());
                    respPacket.Message = $"Set mana to {currentMana}/{maxMana}!";
                }
                catch (System.Exception ex)
                {
                    Logger.WriteLog(LogType.Error, $"Failed to send mana packet: {ex.Message}");
                    respPacket.Message = $"Failed to set mana: {ex.Message}";
                }
                break;

            case "/tech":
                if (parts.Length < 2)
                {
                    respPacket.Message = "Invalid tech command! Usage: /tech <value>";
                    break;
                }

                if (!short.TryParse(parts[1], out var tech))
                {
                    respPacket.Message = $"Invalid tech value: {parts[1]}. Must be a number.";
                    break;
                }

                try
                {
                    character.Stats.AttributeTech = tech;
                    character.SaveStats();
                    connection.SendGamePacket(StatsPacket());
                    respPacket.Message = $"Set Tech to {tech}! (Max HP now {character.Stats.MaxHp})";
                }
                catch (System.Exception ex)
                {
                    Logger.WriteLog(LogType.Error, $"Failed to send tech packet: {ex.Message}");
                    respPacket.Message = $"Failed to set tech: {ex.Message}";
                }
                break;

            case "/combat":
                if (parts.Length < 2)
                {
                    respPacket.Message = "Invalid combat command! Usage: /combat <value>";
                    break;
                }

                if (!short.TryParse(parts[1], out var combat))
                {
                    respPacket.Message = $"Invalid combat value: {parts[1]}. Must be a number.";
                    break;
                }

                try
                {
                    character.Stats.AttributeCombat = combat;
                    character.SaveStats();
                    connection.SendGamePacket(StatsPacket());
                    respPacket.Message = $"Set Combat to {combat}!";
                }
                catch (System.Exception ex)
                {
                    Logger.WriteLog(LogType.Error, $"Failed to send combat packet: {ex.Message}");
                    respPacket.Message = $"Failed to set combat: {ex.Message}";
                }
                break;

            case "/theory":
                if (parts.Length < 2)
                {
                    respPacket.Message = "Invalid theory command! Usage: /theory <value>";
                    break;
                }

                if (!short.TryParse(parts[1], out var theory))
                {
                    respPacket.Message = $"Invalid theory value: {parts[1]}. Must be a number.";
                    break;
                }

                try
                {
                    character.Stats.AttributeTheory = theory;
                    character.SaveStats();
                    connection.SendGamePacket(StatsPacket());
                    respPacket.Message = $"Set Theory to {theory}!";
                }
                catch (System.Exception ex)
                {
                    Logger.WriteLog(LogType.Error, $"Failed to send theory packet: {ex.Message}");
                    respPacket.Message = $"Failed to set theory: {ex.Message}";
                }
                break;

            case "/perception":
                if (parts.Length < 2)
                {
                    respPacket.Message = "Invalid perception command! Usage: /perception <value>";
                    break;
                }

                if (!short.TryParse(parts[1], out var perception))
                {
                    respPacket.Message = $"Invalid perception value: {parts[1]}. Must be a number.";
                    break;
                }

                try
                {
                    character.Stats.AttributePerception = perception;
                    character.SaveStats();
                    connection.SendGamePacket(StatsPacket());
                    respPacket.Message = $"Set Perception to {perception}!";
                }
                catch (System.Exception ex)
                {
                    Logger.WriteLog(LogType.Error, $"Failed to send perception packet: {ex.Message}");
                    respPacket.Message = $"Failed to set perception: {ex.Message}";
                }
                break;

            case "/allstats":
                if (parts.Length < 2)
                {
                    respPacket.Message = "Invalid allstats command! Usage: /allstats <value> (sets Tech/Combat/Theory/Perception)";
                    break;
                }

                if (!short.TryParse(parts[1], out var allStats))
                {
                    respPacket.Message = $"Invalid value: {parts[1]}. Must be a number.";
                    break;
                }

                try
                {
                    character.Stats.AttributeTech = allStats;
                    character.Stats.AttributeCombat = allStats;
                    character.Stats.AttributeTheory = allStats;
                    character.Stats.AttributePerception = allStats;
                    character.SaveStats();
                    connection.SendGamePacket(StatsPacket());
                    respPacket.Message = $"Set all 4 attributes to {allStats}! (Max HP now {character.Stats.MaxHp})";
                }
                catch (System.Exception ex)
                {
                    Logger.WriteLog(LogType.Error, $"Failed to send allstats packet: {ex.Message}");
                    respPacket.Message = $"Failed to set all stats: {ex.Message}";
                }
                break;

            case "/conetest":
                if (character?.CurrentVehicle == null)
                {
                    respPacket.Message = "Need a vehicle to set cone-test.";
                    break;
                }

                if (parts.Length < 2 || !int.TryParse(parts[1], out var coneSpray))
                {
                    respPacket.Message = "Usage: /conetest <spray> [arcDeg] [range]  (spray 0 = reset to weapon values)";
                    break;
                }

                var coneVeh = character.CurrentVehicle;
                if (coneSpray <= 0)
                {
                    coneVeh.DebugConeSpray = 0;
                    coneVeh.DebugConeArcRad = 0;
                    coneVeh.DebugConeRange = 0;
                    respPacket.Message = "Cone-test overrides cleared (using weapon clonebase values).";
                    break;
                }

                var coneArcDeg = 45f;
                if (parts.Length >= 3 && float.TryParse(parts[2], out var pArcDeg))
                    coneArcDeg = pArcDeg;
                var coneRange = 0f;
                if (parts.Length >= 4 && float.TryParse(parts[3], out var pRange))
                    coneRange = pRange;

                coneVeh.DebugConeSpray = coneSpray;
                coneVeh.DebugConeArcRad = coneArcDeg * (float)System.Math.PI / 180f;
                coneVeh.DebugConeRange = coneRange;
                respPacket.Message = $"Cone-test: spray={coneSpray} arc={coneArcDeg}° range={(coneRange > 0 ? coneRange.ToString() : "weapon")}. Hard-target an enemy with others nearby and fire.";
                break;

            case "/attrpoints":
            case "/attributepoints":
                if (parts.Length < 2)
                {
                    respPacket.Message = "Invalid attribute points command! Usage: /attrpoints <value>";
                    break;
                }

                if (!short.TryParse(parts[1], out var attrPoints))
                {
                    respPacket.Message = $"Invalid attribute points value: {parts[1]}. Must be a number.";
                    break;
                }

                try
                {
                    character.Stats.AttributePoints = attrPoints;
                    character.SaveStats();
                    connection.SendGamePacket(StatsPacket());
                    respPacket.Message = $"Set Attribute Points to {attrPoints}!";
                }
                catch (System.Exception ex)
                {
                    Logger.WriteLog(LogType.Error, $"Failed to send attribute points packet: {ex.Message}");
                    respPacket.Message = $"Failed to set attribute points: {ex.Message}";
                }
                break;

            case "/skillpoints":
                if (parts.Length < 2)
                {
                    respPacket.Message = "Invalid skill points command! Usage: /skillpoints <value>";
                    break;
                }

                if (!short.TryParse(parts[1], out var skillPoints))
                {
                    respPacket.Message = $"Invalid skill points value: {parts[1]}. Must be a number.";
                    break;
                }

                try
                {
                    character.Stats.SkillPoints = skillPoints;
                    character.SaveStats();
                    connection.SendGamePacket(StatsPacket());
                    respPacket.Message = $"Set Skill Points to {skillPoints}!";
                }
                catch (System.Exception ex)
                {
                    Logger.WriteLog(LogType.Error, $"Failed to send skill points packet: {ex.Message}");
                    respPacket.Message = $"Failed to set skill points: {ex.Message}";
                }
                break;

            case "/research":
            case "/researchpoints":
                if (parts.Length < 2)
                {
                    respPacket.Message = "Invalid research points command! Usage: /research <value>";
                    break;
                }

                if (!short.TryParse(parts[1], out var researchPoints))
                {
                    respPacket.Message = $"Invalid research points value: {parts[1]}. Must be a number.";
                    break;
                }

                try
                {
                    character.Stats.ResearchPoints = researchPoints;
                    character.SaveStats();
                    connection.SendGamePacket(StatsPacket());
                    respPacket.Message = $"Set Research Points to {researchPoints}!";
                }
                catch (System.Exception ex)
                {
                    Logger.WriteLog(LogType.Error, $"Failed to send research points packet: {ex.Message}");
                    respPacket.Message = $"Failed to set research points: {ex.Message}";
                }
                break;

            case "/coords":
            case "/pos":
            {
                if (character == null)
                {
                    respPacket.Message = "No character loaded.";
                    break;
                }

                var cp = character.Position;
                var mapId = character.Map?.ContinentId ?? -1;
                var msg = $"map={mapId} char=({cp.X:F1}, {cp.Y:F1}, {cp.Z:F1})";

                var veh = character.CurrentVehicle;
                if (veh != null)
                {
                    var vp = veh.Position;
                    msg += $" vehicle=({vp.X:F1}, {vp.Y:F1}, {vp.Z:F1})";

                    // Distance to the tutorial gate trigger 17916 (l0_col_delete_TierDoors) for gate work.
                    if (mapId == 707)
                    {
                        var dx = vp.X - 235.5f;
                        var dy = vp.Y - 8.2f;
                        var dz = vp.Z - 137.5f;
                        var dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                        msg += $" | gateTrigger17916 dist={dist:F1} (radius 20)";
                    }
                }

                CoordsLogger.Log(msg);
                respPacket.Message = msg;
                break;
            }

            case "/opengate":
                if (character?.CurrentVehicle == null || character.Map == null)
                {
                    respPacket.Message = "Need a vehicle on a map.";
                    break;
                }

                // Fire the REAL blocking-gate trigger 14097 'l1_coll_opendoor_1' reactions over the
                // verified 0x206C path, bypassing its (stubbed) logic-var conditions [5!=4;2==4]:
                //   14098 = Death door 5735, 14101 = Activate actuator 14100, 16307 = Activate physics remover 16305.
                // Verifies 5735/14097 is the actual gate and that the reaction path opens it.
                character.Map.TriggerReactions(character.CurrentVehicle, new List<long> { 14098L, 14101L, 16307L });
                CoordsLogger.Log("OPENGATE: fired trigger 14097 reactions [14098,14101,16307] via TriggerReactions");
                respPacket.Message = "Fired gate-14097 reactions [death 5735, actuator, physics]. Watch the gate.";
                break;

            case "/destroygate":
                if (character?.Map == null)
                {
                    respPacket.Message = "Need a map.";
                    break;
                }

                // Brute-force alternative: directly destroy the door object + its physics barrier.
                foreach (var gc in new long[] { 5735L, 16305L })
                {
                    connection.SendGamePacket(new DestroyObjectPacket(new TFID(gc, false)));
                    CoordsLogger.Log($"DESTROYGATE: DestroyObject coid={gc}");
                }
                respPacket.Message = "Sent DestroyObject for door 5735 + physics 16305. Watch the gate.";
                break;

            // ---- R4 continent-object unlock/relock test harness (deterministic, isolates R4 from mission flow) ----
            case "/contstate":
            {
                if (character == null)
                {
                    respPacket.Message = "No character loaded.";
                    break;
                }

                var snapshot = character.GetExplorationSnapshot();
                if (snapshot.Count == 0)
                {
                    respPacket.Message = "No continents unlocked (exploration dict empty).";
                    break;
                }

                var sb = new System.Text.StringBuilder("Unlocked continents (id -> exploredBits):\n");
                foreach (var kv in snapshot.OrderBy(k => k.Key))
                    sb.Append($"  {kv.Key} {ContinentName(kv.Key)} bits=0x{kv.Value:X}\n");
                respPacket.Message = sb.ToString().TrimEnd();
                break;
            }

            case "/contunlock":
            {
                if (character == null)
                {
                    respPacket.Message = "No character loaded.";
                    break;
                }
                if (parts.Length < 2 || !int.TryParse(parts[1], out var unlockId))
                {
                    respPacket.Message = "Usage: /contunlock <continentId>  (e.g. /contunlock 693 = The Hestia Back Range)";
                    break;
                }

                // Fire the exact server path an UnlockContObj reaction takes (ExplorationManager.UnlockContinent):
                // marks the continent unlocked, persists it, and sends 0x205B UnlockRegion flag=1 -> the client
                // flips the zone-exit gate decal to passable. Deterministic, no reaction/mission needed.
                ExplorationManager.Instance.UnlockContinent(character, unlockId);
                CoordsLogger.Log($"CONTUNLOCK: continent={unlockId} char={character.Name}");
                respPacket.Message = $"Unlocked continent {unlockId} {ContinentName(unlockId)}. Watch the zone-exit gate; /contstate to confirm.";
                break;
            }

            case "/contrelock":
            {
                if (character == null)
                {
                    respPacket.Message = "No character loaded.";
                    break;
                }
                if (parts.Length < 2 || !int.TryParse(parts[1], out var relockId))
                {
                    respPacket.Message = "Usage: /contrelock <continentId>  (e.g. /contrelock 693)";
                    break;
                }

                // Fire the RelockContObj server path: removes the unlock, sends 0x205B flag=0 (client re-locks the
                // gate), and deletes the persisted character_exploration row.
                ExplorationManager.Instance.RelockContinent(character, relockId);
                CoordsLogger.Log($"CONTRELOCK: continent={relockId} char={character.Name}");
                // NOTE: the retail client's RelockContinentObject skips the exit-decal rebuild on the remove
                // branch, so the gate mesh may NOT visibly re-close until you re-zone. /contstate + the deleted
                // char_exploration DB row are the source of truth here, not the on-screen gate.
                respPacket.Message = $"Relocked continent {relockId} {ContinentName(relockId)}. State cleared + DB row deleted. Confirm with /contstate (gate mesh may not visibly re-close until you re-zone).";
                break;
            }

            // R5 diagnostic: show the mission-accept NPC-giver guard decision for a (mission, npc) pair.
            case "/missionguard":
            {
                if (parts.Length < 3 || !int.TryParse(parts[1], out var mgMission) || !int.TryParse(parts[2], out var mgNpc))
                {
                    respPacket.Message = "Usage: /missionguard <missionId> <npcCbid>  (e.g. /missionguard 3035 12447 = accept Red Tape as if talking to Gunny)";
                    break;
                }

                var mgM = AssetManager.Instance.GetMission(mgMission);
                if (mgM == null)
                {
                    respPacket.Message = $"Mission {mgMission} not found.";
                    break;
                }

                var giverCbid = mgM.NPC;
                string CbName(int cbid) => cbid <= 0 ? "(none)" : (AssetManager.Instance.GetCloneBase(cbid)?.CloneBaseSpecific.ShortDesc ?? "?");
                var allowed = NpcInteractHandler.IsMissionGrantAllowedForNpc(giverCbid, mgNpc);
                var reason = mgNpc <= 0 ? "npc unresolved -> continent guard governs"
                    : giverCbid <= 0 ? "mission has no specific giver (auto/no-giver)"
                    : giverCbid == mgNpc ? "giver matches the npc"
                    : "WRONG GIVER -> refused";
                respPacket.Message =
                    $"Mission {mgMission} '{mgM.Title}' (cont {mgM.Continent}) giver=cbid {giverCbid} '{CbName(giverCbid)}'. " +
                    $"Accept from npc cbid {mgNpc} '{CbName(mgNpc)}': {(allowed ? "ALLOWED" : "REFUSED")} ({reason}). " +
                    $"[note: the live accept path ALSO applies the continent guard]";
                break;
            }

            case "/nearby":
            {
                if (character?.CurrentVehicle == null || character.Map == null)
                {
                    respPacket.Message = "Need a vehicle on a map.";
                    break;
                }

                var radius = 20f;
                if (parts.Length >= 2 && float.TryParse(parts[1], out var r))
                    radius = r;

                var p = character.CurrentVehicle.Position;
                CoordsLogger.Log($"NEARBY: center=({p.X:F1},{p.Y:F1},{p.Z:F1}) radius={radius:F0}");
                var count = 0;
                foreach (var kvp in character.Map.Objects)
                {
                    var op = kvp.Value.Position;
                    var dx = op.X - p.X;
                    var dy = op.Y - p.Y;
                    var dz = op.Z - p.Z;
                    var d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (d <= radius)
                    {
                        CoordsLogger.Log($"NEARBY:   coid={kvp.Key.Coid} cbid={kvp.Value.CBID} dist={d:F1} pos=({op.X:F1},{op.Y:F1},{op.Z:F1}) type={kvp.Value.GetType().Name} faction={kvp.Value.Faction} hp={kvp.Value.GetCurrentHP()}/{kvp.Value.GetMaximumHP()} invinc={kvp.Value.IsInvincible}");
                        count++;
                    }
                }

                respPacket.Message = $"Logged {count} objects within {radius:F0}u to coords.log.";
                break;
            }

            case "/destroy":
            {
                if (character?.Map == null)
                {
                    respPacket.Message = "Need a map.";
                    break;
                }

                if (parts.Length < 2 || !long.TryParse(parts[1], out var dcoid))
                {
                    respPacket.Message = "Usage: /destroy <coid>";
                    break;
                }

                connection.SendGamePacket(new DestroyObjectPacket(new TFID(dcoid, false)));
                CoordsLogger.Log($"DESTROY: DestroyObject coid={dcoid}");
                respPacket.Message = $"Sent DestroyObject for coid {dcoid}.";
                break;
            }

            case "/unequip":
            {
                if (character?.CurrentVehicle == null)
                {
                    respPacket.Message = "You are not in a vehicle!";
                    break;
                }

                var uveh = character.CurrentVehicle;
                var turret = uveh.WeaponTurret;
                if (turret == null)
                {
                    respPacket.Message = "No turret weapon equipped to unequip.";
                    break;
                }

                // Optional cargo cell (default 0,0). Use if (0,0) is occupied on the client.
                byte ux = 0, uy = 0;
                if (parts.Length >= 2) byte.TryParse(parts[1], out ux);
                if (parts.Length >= 3) byte.TryParse(parts[2], out uy);

                var sent = connection.DriveUnequip(uveh, turret, ux, uy);
                respPacket.Message = sent
                    ? $"Sent unequip-turret (0x203E) coid={turret.ObjectId?.Coid} -> cargo ({ux},{uy}). Watch the turret."
                    : "Failed to send unequip (turret not equipped or no ObjectId).";
                break;
            }

            default:
                Logger.WriteLog(LogType.Debug, $"Unhandled chat command: {parts[0]}");
                return;
        }

        if (string.IsNullOrEmpty(respPacket.Message))
            return;

        respPacket.MessageLength = (short)(Encoding.UTF8.GetByteCount(respPacket.Message) + 1);

        if (useGlobalChat)
        {
            connection.SendGamePacket(new ChatPacket
            {
                ChatType = respPacket.ChatType,
                IsGM = respPacket.IsGM,
                Sender = respPacket.Sender,
                Message = respPacket.Message,
                MessageLength = respPacket.MessageLength
            });
            return;
        }

        connection.SendGamePacket(respPacket);
    }

    private static readonly string[] DamageTypeNames = { "physical", "fire", "ice", "corrosion", "spirit", "energy" };

    /// <summary>Parse a damage-type token (name or 0-5 index) to a channel index 0..5, or -1 if unknown.</summary>
    private static int ParseDamageType(string s)
    {
        if (int.TryParse(s, out var idx)) return (idx >= 0 && idx <= 5) ? idx : -1;
        return s.ToLowerInvariant() switch
        {
            "physical" or "phys" or "p" => 0,
            "fire" or "f" => 1,
            "ice" or "i" => 2,
            "corrosion" or "corrosive" or "corr" or "c" => 3,
            "spirit" or "s" => 4,
            "energy" or "e" => 5,
            _ => -1,
        };
    }

    private static string DamageTypeName(int i) => (i >= 0 && i < DamageTypeNames.Length) ? DamageTypeNames[i] : $"type{i}";
}

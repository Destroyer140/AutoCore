using System.Buffers;
using System.IO;

using TNL.Data;
using TNL.Entities;
using TNL.Structures;
using TNL.Types;
using TNL.Utils;

namespace AutoCore.Game.TNL;

using AutoCore.Database.Char.Models;
using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.Extensions;
using AutoCore.Game.Managers;
using AutoCore.Game.Packets;
using AutoCore.Utils;

public partial class TNLConnection : GhostConnection
{
    private static NetClassRepInstance<TNLConnection> _dynClassRep;
#pragma warning disable IDE0052 // Remove unread private members
    private static NetConnectionRep _connRep;
#pragma warning restore IDE0052 // Remove unread private members

    private uint Key { get; set; }
    private long PlayerCoid { get; set; }
    private ushort FragmentCounter { get; set; } = 1;

    public Account Account { get; set; }
    public Character CurrentCharacter { get; set; }

    // SCAR NPC-AI/ghost seam placeholders (#14/#15) — inert unless EnableNpcAiEngine; easy to delete.
    /// <summary>Test-only override for the foreign-vehicle initial ghost mask (recovery harness).</summary>
    public ulong? ForeignVehicleInitialMaskOverrideForTests { get; set; }

    /// <summary>
    /// Placeholder for the reghost-owner experiment: whether the foreign owner block should be
    /// suppressed on this connection's next pack for the given coid. Always false until that
    /// experiment is ported.
    /// </summary>
    public bool ShouldSuppressForeignOwnerOnPack(long coid) => false;

    /// <summary>True after TransferFromGlobalStage3 completes — client local character (+0xe98) exists.</summary>
    private bool _sectorStage3Complete;
    internal bool IsSectorStage3Complete => _sectorStage3Complete;

    /// <summary>
    /// Entry-transfer deferral: a map-transfer reaction firing during initial world entry (before the
    /// client settles) sends a MapInfo that tears down the just-created avatar → client AV (mutant
    /// staging map 698 -> 694 via reaction 4765). We hold such a transfer until the client's first
    /// movement (proof it finished loading the current map), then run it as a normal map change.
    /// </summary>
    private bool _hasMovedSinceEntry;
    internal bool HasMovedSinceEntry => _hasMovedSinceEntry;
    internal void ResetEntryMovementGate() { _hasMovedSinceEntry = false; DeferredEntryTransferMapId = null; }
    internal int? DeferredEntryTransferMapId;

    /// <summary>
    /// Defer vehicle ghost scope/replication until client physics body (vehicle+0x3c) can finish init.
    /// Ghidra: FUN_0053dee0 AV when vehicle+0x3c is NULL during per-frame transform sync.
    /// </summary>
    private const int VehiclePhysicsGuardMs = 4000;
    private long _vehicleGhostScopeAfterMs;
    private bool _vehicleGhostScoped;

    /// <summary>Tracks LMB drag source so drop can tell cargo grid coords from paperdoll widget coords.</summary>
    private long _cursorItemCoid = -1;
    private bool _cursorGrabbedFromEquipSlot;

    /// <summary>The item currently "on the cursor" during an LMB drag. A CARGO item grabbed onto the cursor is
    /// REMOVED from the grid and parked here (off-grid), so the server matches the client — which removes a
    /// grabbed item from its inventory; an EQUIPPED item grabbed onto the cursor stays in its slot but is also
    /// tracked here. Drop/grab resolution checks this BEFORE Cargo/slots (an off-grid held item is otherwise
    /// unfindable). Null when nothing is held. This off-grid model is what makes cargo swap consistent (H-1):
    /// the displaced occupant becomes the new held item. See feedback-follow-verified-spec-directives memory.</summary>
    private SimpleObject _heldItem;

    internal bool ShouldSuppressVehicleGhostMovement() =>
        _sectorStage3Complete && !_vehicleGhostScoped;

    internal void BeginVehiclePhysicsGuard()
    {
        _vehicleGhostScoped = false;
        _vehicleGhostScopeAfterMs = Environment.TickCount64 + VehiclePhysicsGuardMs;
    }

    internal void TryScopeVehicleGhostAfterPhysicsGuard()
    {
        if (_vehicleGhostScoped || !_sectorStage3Complete)
            return;

        if (Environment.TickCount64 < _vehicleGhostScopeAfterMs)
            return;

        var vehicleGhost = CurrentCharacter?.CurrentVehicle?.Ghost;
        if (vehicleGhost == null)
            return;

        // v160 (KEEP): scope the player's own vehicle ghost to their own connection so server ghost
        // updates reach the owning client. Disabled long ago to avoid a DUPLICATE client-side car, but
        // that duplication was since fixed by the vehicle-create work -- re-enabling is safe (live-
        // verified: no dupe) AND fixes real bugs: own-car STAT meters (heat/power/shield on module
        // equip/unequip) now update, and the intermittent "Lost connection" warnings are gone. Does NOT
        // fix boost (own-car POSITION is client-authoritative + car is a client-side FIXED Havok body).
        // Needs broader validation (other maps / multiplayer).
        //
        // 2026-07-07: a diagnostic that DISABLED this call proved it is NOT the boost-pad culprit (boost
        // stayed dead with it off) AND that it is load-bearing: disabling it spiked ping to 600-5000ms and
        // re-exposed self-targeting self-damage. Keep it enabled.
        ObjectLocalScopeAlways(vehicleGhost);
        _vehicleGhostScoped = true;
        Logger.WriteLog(LogType.Debug,
            "Stage3: vehicle ghost scope bypassed to prevent duplication");
    }

    /// <summary>Optional label for NetworkBurstLogger (e.g. mission-sync, journal).</summary>
    private string _outgoingPacketTag;

    internal void SetOutgoingPacketTag(string tag) => _outgoingPacketTag = tag;
    internal void ClearOutgoingPacketTag() => _outgoingPacketTag = null;

    private SFragmentData FragmentGuaranteed { get; } = new();
    private SFragmentData FragmentNonGuaranteed { get; } = new();
    private SFragmentData FragmentGuaranteedOrdered { get; } = new();

    public new static void RegisterNetClassReps()
    {
        ImplementNetConnection(out _dynClassRep, out _connRep, true);

        NetEvent.ImplementNetEvent(out RPCMsgGuaranteed.DynClassRep,                  "RPC_TNLConnection_rpcMsgGuaranteed",                  NetClassMask.NetClassGroupGameMask, 0);
        NetEvent.ImplementNetEvent(out RPCMsgGuaranteedOrdered.DynClassRep,           "RPC_TNLConnection_rpcMsgGuaranteedOrdered",           NetClassMask.NetClassGroupGameMask, 0);
        NetEvent.ImplementNetEvent(out RPCMsgNonGuaranteed.DynClassRep,               "RPC_TNLConnection_rpcMsgNonGuaranteed",               NetClassMask.NetClassGroupGameMask, 0);
        NetEvent.ImplementNetEvent(out RPCMsgGuaranteedFragmented.DynClassRep,        "RPC_TNLConnection_rpcMsgGuaranteedFragmented",        NetClassMask.NetClassGroupGameMask, 0);
        NetEvent.ImplementNetEvent(out RPCMsgGuaranteedOrderedFragmented.DynClassRep, "RPC_TNLConnection_rpcMsgGuaranteedOrderedFragmented", NetClassMask.NetClassGroupGameMask, 0);
        NetEvent.ImplementNetEvent(out RPCMsgNonGuaranteedFragmented.DynClassRep,     "RPC_TNLConnection_rpcMsgNonGuaranteedFragmented",     NetClassMask.NetClassGroupGameMask, 0);
    }

    // Sector ghost pose is ~500 bits per vehicle; TNL's default remote rates (~2500 B/s, ~96ms) starve
    // multi-object pose streams (each ghost gets a pack every few packets → the ~250-500ms "skip-forward"
    // cadence, and on a busy map the backed-up send queue becomes the >5000ms-ping / "Lost connection" stall
    // seen on Back Range). Floor the send rate while ghosting (ComputeNegotiatedRate). Adopted from SCAR
    // (floppy feature/npc-ai) — see data/re_reports/scar_fork_comparison.md.
    public const uint SectorGhostMinSendBandwidth = 20000;
    public const uint SectorGhostMaxSendPeriodMs = 50;

    public TNLConnection()
    {
        SetFixedRateParameters(50, 50, 40000, 40000);
        SetPingTimeouts(7000, 6);
    }

    /// <summary>
    /// After client rate negotiation, keep a send-rate floor whenever this connection ghosts (sector). The
    /// remote's default MaxRecvBandwidth (~2500 B/s) otherwise caps us to ~240 B/packet, so only a few ghost
    /// poses fit per packet and multi-object streams starve (the Back Range ping stall). Cap the period at 50ms
    /// and floor the packet size to SectorGhostMinSendBandwidth × period.
    /// </summary>
    protected override void ComputeNegotiatedRate()
    {
        base.ComputeNegotiatedRate();

        if (!DoesGhostFrom())
            return;

        if (CurrentPacketSendPeriod > SectorGhostMaxSendPeriodMs)
            CurrentPacketSendPeriod = SectorGhostMaxSendPeriodMs;

        var flooredSize = (uint)(SectorGhostMinSendBandwidth * CurrentPacketSendPeriod * 0.001f);
        if (flooredSize > MaxPacketDataSize)
            flooredSize = MaxPacketDataSize;

        if (CurrentPacketSendSize < flooredSize)
            CurrentPacketSendSize = flooredSize;
    }

    /// <summary>Negotiated send period (ms) after the ghost floor — diagnostics.</summary>
    public uint NegotiatedPacketSendPeriodMs => CurrentPacketSendPeriod;

    /// <summary>Negotiated max payload bytes per data packet after the ghost floor — diagnostics.</summary>
    public uint NegotiatedPacketSendSizeBytes => CurrentPacketSendSize;

    ~TNLConnection()
    {
        ResetMissionSessionState();
        DeleteLocalGhosts();

        if (Account != null)
            Logger.WriteLog(LogType.Network, "Client ({0} | {1}) disconnected", Account.Id, Account.Name);
        else
            Logger.WriteLog(LogType.Network, "Client ({0}) disconnected", PlayerCoid);
    }

    public byte[] SerializeGamePacket(BasePacket packet, bool skipOpcode = false)
    {
        using var stream = new MemoryStream(0x4000);
        using var writer = new BinaryWriter(stream);

        if (!skipOpcode)
            writer.Write(packet.Opcode);

        packet.Write(writer);

        // Many packets intentionally "skip" reserved bytes via `writer.BaseStream.Position += N`.
        // With a MemoryStream, advancing Position does NOT automatically extend Length unless we do it.
        stream.SetLength(stream.Position);
        return stream.ToArray();
    }

    public byte[] SendGamePacketAndCapture(
        BasePacket packet,
        RPCGuaranteeType type = RPCGuaranteeType.RPCGuaranteedOrdered,
        bool skipOpcode = false)
    {
        Logger.WriteLog(LogType.Network, "Outgoing Packet: {0}", packet.Opcode);
        var arr = SerializeGamePacket(packet, skipOpcode);
        SendGamePacketBytes(packet, arr, type);
        return arr;
    }

    public void SendGamePacket(BasePacket packet, RPCGuaranteeType type = RPCGuaranteeType.RPCGuaranteedOrdered, bool skipOpcode = false)
    {
        Logger.WriteLog(LogType.Network, "Outgoing Packet: {0}", packet.Opcode);
        SendGamePacketBytes(packet, SerializeGamePacket(packet, skipOpcode), type);
    }

    private void SendGamePacketBytes(BasePacket packet, byte[] arr, RPCGuaranteeType type)
    {

        if (type == RPCGuaranteeType.RPCGuaranteedOrdered && _sectorStage3Complete)
        {
            NetworkBurstLogger.Record(
                PlayerCoid,
                CurrentCharacter?.Name,
                packet.Opcode.ToString(),
                arr.Length,
                _outgoingPacketTag);
        }

        var arrLength = (uint)arr.Length;
        if (arrLength > 1400U)
        {
            ++FragmentCounter;

            var doneSize = 0U;
            var count = (ushort)Math.Ceiling(arrLength / 220.0);
            for (ushort i = 0; i < count; ++i)
            {
                var buffSize = 220U;
                if (buffSize >= arrLength - doneSize)
                    buffSize = arrLength - doneSize;

                var tempBuff = new byte[buffSize];

                Array.Copy(arr, (int)doneSize, tempBuff, 0, (int)buffSize);

                var stream = new ByteBuffer(tempBuff, buffSize);

                doneSize += buffSize;

                switch (type)
                {
                    case RPCGuaranteeType.RPCGuaranteed:
                        rpcMsgGuaranteedFragmented((uint)packet.Opcode, FragmentCounter, i, count, stream);
                        break;

                    case RPCGuaranteeType.RPCGuaranteedOrdered:
                        rpcMsgGuaranteedOrderedFragmented((uint)packet.Opcode, FragmentCounter, i, count, stream);
                        break;

                    case RPCGuaranteeType.RPCUnguaranteed:
                        rpcMsgNonGuaranteedFragmented((uint)packet.Opcode, FragmentCounter, i, count, stream);
                        break;
                }
            }
        }
        else
        {
            var stream = new ByteBuffer(arr, arrLength);

            switch (type)
            {
                case RPCGuaranteeType.RPCGuaranteed:
                    rpcMsgGuaranteed((uint)packet.Opcode, stream);
                    break;

                case RPCGuaranteeType.RPCGuaranteedOrdered:
                    rpcMsgGuaranteedOrdered((uint)packet.Opcode, stream);
                    break;

                case RPCGuaranteeType.RPCUnguaranteed:
                    rpcMsgNonGuaranteed((uint)packet.Opcode, stream);
                    break;
            }
        }
    }
    #region Handler

    private void HandlePacket(ByteBuffer buffer)
    {
        var reader = new BinaryReader(new MemoryStream(buffer.GetBuffer()));
        var rawOpcode = reader.ReadUInt32();
        var gameOpcode = (GameOpcode)rawOpcode;

        // Check if the opcode is a valid enum value
        if (!Enum.IsDefined(typeof(GameOpcode), gameOpcode))
        {
            Logger.WriteLog(LogType.Error, "Unknown GameOpcode received from client: 0x{0:X} ({1})", rawOpcode, rawOpcode);
        }

        switch (gameOpcode)
        {
            case GameOpcode.CreatureMoved:
            case GameOpcode.VehicleMoved:
            case GameOpcode.AutoPatrol: // per-tick patrol notify; floods the log during driving
            case GameOpcode.ItemPickup: // client auto-polls pickup ~10Hz for any nearby ground drop
                break;

            default:
                Logger.WriteLog(LogType.Network, "Incoming Packet: {0}", gameOpcode);
                break;
        }

        try
        {
            switch (gameOpcode)
            {
                // Global
                case GameOpcode.LoginRequest:
                    HandleLoginRequestPacket(reader);
                    break;

                case GameOpcode.LoginNewCharacter:
                    HandleLoginNewCharacterPacket(reader);
                    break;

                case GameOpcode.LoginDeleteCharacter:
                    HandleLoginDeleteCharacterPacket(reader);
                    break;

                case GameOpcode.News:
                    HandleNewsPacket(reader);
                    break;

                case GameOpcode.Login:
                    HandleLoginPacket(reader);
                    break;

                case GameOpcode.Disconnect:
                    HandleDisconnectPacket(reader);
                    break;

                case GameOpcode.Chat:
                    ChatManager.Instance.HandleChatPacket(this, reader);
                    break;

                case GameOpcode.GetFriends:
                    //SocialManager.GetFriends(this);
                    break;

                case GameOpcode.GetEnemies:
                    //SocialManager.GetEnemies(this);
                    break;

                case GameOpcode.GetIgnored:
                    //SocialManager.GetIgnored(this);
                    break;

                case GameOpcode.AddFriend:
                    //SocialManager.AddEntry(this, reader, SocialType.Friend);
                    break;

                case GameOpcode.AddEnemy:
                    //SocialManager.AddEntry(this, reader, SocialType.Enemy);
                    break;

                case GameOpcode.AddIgnore:
                    //SocialManager.AddEntry(this, reader, SocialType.Ignore);
                    break;

                case GameOpcode.RemoveFriend:
                    //SocialManager.RemoveEntry(this, reader.ReadPadding(4).ReadLong(), SocialType.Friend);
                    break;

                case GameOpcode.RemoveEnemy:
                    //SocialManager.RemoveEntry(this, reader.ReadPadding(4).ReadLong(), SocialType.Enemy);
                    break;

                case GameOpcode.RemoveIgnore:
                    //SocialManager.RemoveEntry(this, reader.ReadPadding(4).ReadLong(), SocialType.Ignore);
                    break;

                case GameOpcode.RequestClanInfo:
                    //ClanManager.RequestInfo(this);
                    break;

                case GameOpcode.ConvoyMissionsRequest:
                    HandleConvoyMissionsRequest(reader);
                    break;

                case GameOpcode.RequestClanName:
                    ClanManager.Instance.HandleRequestClanNamePacket(CurrentCharacter, reader);
                    break;

                case GameOpcode.ClanUpdate:
                    ClanManager.Instance.HandleClanUpdatePacket(CurrentCharacter, reader);
                    break;

                // Sector
                case GameOpcode.TransferFromGlobal:
                    HandleTransferFromGlobalPacket(reader);
                    break;

                case GameOpcode.TransferFromGlobalStage2:
                    HandleTransferFromGlobalStage2Packet(reader);
                    break;

                case GameOpcode.TransferFromGlobalStage3:
                    HandleTransferFromGlobalStage3Packet(reader);
                    break;

                case GameOpcode.UpdateFirstTimeFlagsRequest:
                    HandleUpdateFirstTimeFlagsRequest(reader);
                    break;

                case GameOpcode.Broadcast:
                    ChatManager.Instance.HandleBroadcastPacket(this, reader);
                    break;

                case GameOpcode.CreatureMoved:
                    HandleCreatureMovedPacket(reader);
                    break;

                case GameOpcode.VehicleMoved:
                    HandleVehicleMovedPacket(reader);
                    break;

                case GameOpcode.MapTransferRequest:
                    MapManager.Instance.HandleTransferRequestPacket(CurrentCharacter, reader);
                    break;

                case GameOpcode.RespawnInSector:
                    RespawnManager.Instance.HandleRespawnInSectorPacket(CurrentCharacter, reader);
                    break;

                case GameOpcode.MissionDialogResponse:
                    HandleMissionDialogResponse(reader);
                    break;

                case GameOpcode.ChangeCombatModeRequest:
                    MapManager.Instance.HandleChangeCombatModeRequest(CurrentCharacter, reader);
                    break;

                case GameOpcode.ChangeBattleModeRequest:
                    MapManager.Instance.HandleChangeBattleModeRequest(CurrentCharacter, reader);
                    break;

                case GameOpcode.ItemPickup:
                    HandleItemPickupPacket(reader);
                    break;

                case GameOpcode.InventoryGrab:
                    HandleInventoryGrabPacket(reader);
                    break;

                case GameOpcode.InventoryDrop:
                    HandleInventoryDropPacket(reader);
                    break;

                case GameOpcode.InventoryEquip:
                    HandleInventoryEquipPacket(reader);
                    break;

                case GameOpcode.InventoryUnequip:
                    HandleInventoryUnequipPacket(reader);
                    break;

                case GameOpcode.InventoryUseItem:
                    HandleInventoryUseItemPacket(reader);
                    break;

                case GameOpcode.InventorySort:
                    HandleInventorySortPacket(reader);
                    break;

                case GameOpcode.UseObject:
                    HandleUseObjectPacket(reader);
                    break;

                case GameOpcode.StuntComplete:
                    HandleStuntCompletePacket(reader);
                    break;

                case GameOpcode.AutoPatrol:
                    NpcInteractHandler.HandleAutoPatrol(this);
                    break;

                case GameOpcode.Firing:
                    // Local-only client firing notify; server-authoritative combat is driven by
                    // VehicleMoved (Firing bits + Target) -> Vehicle.ProcessCombatInternal. No-op.
                    break;

                case GameOpcode.RequestCastSkill:
                    // 0x2030: client weapon/skill fire notify (target TFID + dir). Basic-weapon
                    // damage already flows via VehicleMoved; skill casts not yet implemented.
                    Logger.WriteLog(LogType.Network, "RequestCastSkill (0x2030) received (handled via VehicleMoved combat path).");
                    break;

                case GameOpcode.Damage:
                    // 0x2023 is server->client only; never expected inbound.
                    break;

                case GameOpcode.RequestObject:
                    HandleRequestObjectPacket(reader);
                    break;

                default:
                    Logger.WriteLog(LogType.Error, "Unhandled Opcode: {0}", gameOpcode);
                    break;
            }
        }
        catch (Exception e)
        {
            Logger.WriteLog(LogType.Error, "Caught exception while handling packets!");
            Logger.WriteLog(LogType.Error, "Exception: {0}", e);
        }
    }
    #endregion

    #region RPC Calls
#pragma warning disable IDE1006 // Naming Styles
    public void rpcMsgGuaranteed(uint type, ByteBuffer data)
    #region rpcMsgGuaranteed
    {
        var rpcEvent = new RPCMsgGuaranteed();
        rpcEvent.Functor.Set(new object[] { type, data });

        PostNetEvent(rpcEvent);
    }

    private void rpcMsgGuaranteed_remote(uint _, ByteBuffer data)
    #endregion
    {
        HandlePacket(data);
    }

    public void rpcMsgGuaranteedOrdered(uint type, ByteBuffer data)
    #region rpcMsgGuaranteedOrdered
    {
        var rpcEvent = new RPCMsgGuaranteedOrdered();
        rpcEvent.Functor.Set(new object[] { type, data });

        PostNetEvent(rpcEvent);
    }

    private void rpcMsgGuaranteedOrdered_remote(uint _, ByteBuffer data)
    #endregion
    {
        HandlePacket(data);
    }

    public void rpcMsgNonGuaranteed(uint type, ByteBuffer data)
    #region rpcMsgNonGuaranteed
    {
        var rpcEvent = new RPCMsgNonGuaranteed();
        rpcEvent.Functor.Set(new object[] { type, data });

        PostNetEvent(rpcEvent);
    }

    private void rpcMsgNonGuaranteed_remote(uint _, ByteBuffer data)
    #endregion
    {
        HandlePacket(data);
    }

    public void rpcMsgGuaranteedFragmented(uint type, ushort fragment, ushort fragmentId, ushort fragmentCount, ByteBuffer data)
    #region rpcMsgGuaranteedFragmented
    {
        var rpcEvent = new RPCMsgGuaranteedFragmented();
        rpcEvent.Functor.Set(new object[] { type, fragment, fragmentId, fragmentCount, data });

        PostNetEvent(rpcEvent);
    }

    private void rpcMsgGuaranteedFragmented_remote(uint type, ushort fragment, ushort fragmentId, ushort fragmentCount, ByteBuffer data)
    #endregion
    {
        Console.WriteLine("MsgGuaranteedFragmented | Type: {0} | Fragment: {1} | FragmentId: {2} | FragmentCount: {3}", type, fragment, fragmentId, fragmentCount);

        ProcessFragment(data, FragmentGuaranteed, type, fragment, fragmentId, fragmentCount);
    }

    public void rpcMsgGuaranteedOrderedFragmented(uint type, ushort fragment, ushort fragmentId, ushort fragmentCount, ByteBuffer data)
    #region rpcMsgGuaranteedOrderedFragmented
    {
        var rpcEvent = new RPCMsgGuaranteedOrderedFragmented();
        rpcEvent.Functor.Set(new object[] { type, fragment, fragmentId, fragmentCount, data });

        PostNetEvent(rpcEvent);
    }

    private void rpcMsgGuaranteedOrderedFragmented_remote(uint type, ushort fragment, ushort fragmentId, ushort fragmentCount, ByteBuffer data)
    #endregion
    {
        Console.WriteLine("MsgGuaranteedOrderedFragmented | Type: {0} | Fragment: {1} | FragmentId: {2} | FragmentCount: {3}", type, fragment, fragmentId, fragmentCount);

        ProcessFragment(data, FragmentGuaranteedOrdered, type, fragment, fragmentId, fragmentCount);
    }

    public void rpcMsgNonGuaranteedFragmented(uint type, ushort fragment, ushort fragmentId, ushort fragmentCount, ByteBuffer data)
    #region rpcMsgNonGuaranteedFragmented
    {
        var rpcEvent = new RPCMsgNonGuaranteedFragmented();
        rpcEvent.Functor.Set(new object[] { type, fragment, fragmentId, fragmentCount, data });

        PostNetEvent(rpcEvent);
    }

    private void rpcMsgNonGuaranteedFragmented_remote(uint type, ushort fragment, ushort fragmentId, ushort fragmentCount, ByteBuffer data)
    #endregion
    {
        Console.WriteLine("MsgNonGuaranteedFragmented | Type: {0} | Fragment: {1} | FragmentId: {2} | FragmentCount: {3}", type, fragment, fragmentId, fragmentCount);

        ProcessFragment(data, FragmentNonGuaranteed, type, fragment, fragmentId, fragmentCount);
    }
#pragma warning restore IDE1006 // Naming Styles
    #endregion RPC Calls

    public override NetClassRep GetClassRep()
    {
        return _dynClassRep;
    }

    public void SetPlayerCOID(long connId)
    {
        PlayerCoid = connId;
    }

    public long GetPlayerCOID()
    {
        return PlayerCoid;
    }

    public override NetClassGroup GetNetClassGroup()
    {
        return NetClassGroup.NetClassGroupGame;
    }

    public void GetFixedRateParameters(out uint minPacketSendPeriod, out uint minPacketRecvPeriod, out uint maxSendBandwidth, out uint maxRecvBandwidth)
    {
        minPacketSendPeriod = LocalRate.MinPacketSendPeriod;
        minPacketRecvPeriod = LocalRate.MinPacketRecvPeriod;
        maxSendBandwidth    = LocalRate.MaxSendBandwidth;
        maxRecvBandwidth    = LocalRate.MaxRecvBandwidth;
    }

    public override void WriteConnectRequest(BitStream stream)
    {
        base.WriteConnectRequest(stream);

        if (Interface is not TNLInterface tInterface)
            return;

        stream.Write(TNLInterface.Version);
        stream.Write(Key);
        stream.Write(PlayerCoid);
    }

    public override bool ReadConnectRequest(BitStream stream, ref string errorString)
    {
        if (!base.ReadConnectRequest(stream, ref errorString))
        {
            Logger.WriteLog(LogType.Error, $"ReadConnectRequest: Base class validation failed: {errorString}");
            return false;
        }

        if (!stream.Read(out int version))
        {
            errorString = "Incorrect Version";
            Logger.WriteLog(LogType.Error, "ReadConnectRequest: Failed to read version");
            return false;
        }

        var expectedVersion = TNLInterface.Version;
        if (Interface is TNLInterface tInterface)
        {
            expectedVersion = tInterface.ExpectedVersion;
        }

        if (version != expectedVersion)
        {
            if (Interface is TNLInterface tInterface2 && tInterface2.AllowVersionMismatch)
            {
                Logger.WriteLog(LogType.Network, $"ReadConnectRequest: Version mismatch allowed. Expected: {expectedVersion}, Got: {version}");
            }
            else
            {
                errorString = "Incorrect Version";
                Logger.WriteLog(LogType.Error, $"ReadConnectRequest: Version mismatch. Expected: {expectedVersion}, Got: {version}");
                return false;
            }
        }

        if (!stream.Read(out uint key))
        {
            errorString = "Unknown Key";
            Logger.WriteLog(LogType.Error, "ReadConnectRequest: Failed to read key");
            return false;
        }

        if (!stream.Read(out long playerCoid))
        {
            errorString = "Unknown player ID";
            Logger.WriteLog(LogType.Error, "ReadConnectRequest: Failed to read playerCoid");
            return false;
        }

        Key = key;
        PlayerCoid = playerCoid;

        Logger.WriteLog(LogType.Network, $"ReadConnectRequest: Successfully read connection request. Version: {version}, Key: {key}, PlayerCoid: {playerCoid}");
        return true;
    }

    public override void OnConnectionEstablished()
    {
        base.OnConnectionEstablished();

        if (Interface is TNLInterface tInterface && tInterface.DoGhosting)
        {
            SetGhostTo(false);
            SetGhostFrom(true);
            // Re-apply the rate floor now that DoesGhostFrom() is true (the ctor negotiated without ghost).
            SetFixedRateParameters(50, 50, 40000, 40000);
            ActivateGhosting();
            Logger.WriteLog(LogType.Network,
                "Sector ghost rates: period={0}ms packetSize={1}B (floor bw={2} B/s period<={3}ms)",
                NegotiatedPacketSendPeriodMs, NegotiatedPacketSendSizeBytes,
                SectorGhostMinSendBandwidth, SectorGhostMaxSendPeriodMs);
        }

        Logger.WriteLog(LogType.Network, $"Client ({PlayerCoid}) connected from {GetNetAddressString()}");
    }

    public override void OnConnectionTerminated(TerminationReason reason, string reasonString)
    {
        _sectorStage3Complete = false;
        _vehicleGhostScoped = false;
        _vehicleGhostScopeAfterMs = 0;

        NetworkBurstLogger.ClearConnection(PlayerCoid);

        if (CurrentCharacter != null)
        {
            // SS-04: drop ownership before teardown so chat/send paths cannot use a dead connection.
            CurrentCharacter.SetOwningConnection(null);
            CurrentCharacter.SetMap(null);
            CurrentCharacter.CurrentVehicle.SetMap(null);
            CurrentCharacter.ClearGhost();
            CurrentCharacter.CurrentVehicle.ClearGhost();
            // Drop living entities from the global registry before clearing the connection
            // binding so reconnect loads a fresh character/vehicle (SS-03).
            ObjectManager.Instance.UnregisterCharacterSession(CurrentCharacter);
            MissionPersistence.Instance.FlushPending(); // drain any pending mission writes before the session ends
            CargoPersistence.Save(CurrentCharacter); // snapshot cargo so it survives relog
            CurrentCharacter = null;
        }

        var accountInfo = Account != null ? $"Account: {Account.Id} ({Account.Name})" : "Not authenticated";
        Logger.WriteLog(LogType.Network, $"Client ({PlayerCoid}) disconnected from {GetNetAddressString()}. Reason: {reason}, Details: {reasonString}, {accountInfo}");
    }

    public override void PrepareWritePacket()
    {
        base.PrepareWritePacket();

        if (!_sectorStage3Complete)
            return;

        TryScopeVehicleGhostAfterPhysicsGuard();

        TryRunScheduledMissionSync();
        TrySendPendingObjectiveState();
        TrySendPendingMissionFinish();
        TrySendPendingTurnInDialog();
        TrySendPendingFollowUpDialog();
        NpcInteractHandler.TryTickChanneling(this);

        if (Ghosting && CurrentCharacter != null && CurrentCharacter.CurrentVehicle != null && CurrentCharacter.CurrentVehicle.Map != null)
        {
            if (!ShouldSuppressCollisionTriggers())
                TriggerManager.Instance.CheckTriggersFor(CurrentCharacter?.CurrentVehicle);

            // Repair pads / SCAB fields heal the vehicle while parked on them (mission 3050); the SCAB-field
            // trigger then completes the objective once health hits 100% (var[64] type-7).
            RepairPadManager.Instance.Tick(CurrentCharacter);
        }
    }

    public NetObject GetGhost() => GetScopeObject();

    public int GetTimeSinceLastMessage() => Interface.GetCurrentTime() - LastPacketRecvTime;

    private void ProcessFragment(ByteBuffer theData, SFragmentData sFragment, uint _, ushort fragment, ushort fragmentId, ushort fragmentCount)
    {
        if (sFragment.FragmentId != fragment)
        {
            if (fragment > 0)
                Console.WriteLine("Dropped fragment: {0} vs {1}", sFragment.FragmentId, fragment);

            sFragment.FragmentId = fragment;
            sFragment.TotalSize = 0;
            sFragment.MapFragments.Clear();
        }

        sFragment.MapFragments.Add(fragmentId, theData);
        sFragment.TotalSize += theData.GetBufferSize();

        if (sFragment.MapFragments.Count == fragmentCount)
        {
            Console.WriteLine("Reassembling fragment {0} ({1} fragments", sFragment.FragmentId, fragmentCount);

            var combined = new ByteBuffer(sFragment.TotalSize);

            var off = 0U;

            for (var i = 0; i < sFragment.MapFragments.Count; ++i)
            {
                if (!sFragment.MapFragments.ContainsKey(i))
                {
                    Console.WriteLine("Big error! Fragment doesn't contain a buffer! Fragment: {0} | Index: {1}", fragment, i);
                    return;
                }

                var buff = sFragment.MapFragments[i];

                Array.Copy(buff.GetBuffer(), 0, combined.GetBuffer(), off, buff.GetBufferSize());
                off += buff.GetBufferSize();
            }

            sFragment.FragmentId = 0;
            sFragment.TotalSize = 0;
            sFragment.MapFragments.Clear();

            HandlePacket(combined);
        }
    }

    private class SFragmentData
    {
        public uint FragmentId { get; set; } = 0;
        public uint TotalSize { get; set; } = 0;
        public Dictionary<int, ByteBuffer> MapFragments { get; } = new();
    }

    #region RPC Classes
    private class RPCMsgGuaranteed : RPCEvent
    {
        public static NetClassRepInstance<RPCMsgGuaranteed> DynClassRep;
        public RPCMsgGuaranteed()
            : base(RPCGuaranteeType.RPCGuaranteed, RPCDirection.RPCDirAny)
        { Functor = new FunctorDecl<TNLConnection>("rpcMsgGuaranteed_remote", new[] { typeof(uint), typeof(ByteBuffer) }); }
        public override bool CheckClassType(object obj) { return (obj as TNLConnection) != null; }
        public override NetClassRep GetClassRep() { return DynClassRep; }
    }

    private class RPCMsgGuaranteedOrdered : RPCEvent
    {
        public static NetClassRepInstance<RPCMsgGuaranteedOrdered> DynClassRep;
        public RPCMsgGuaranteedOrdered()
            : base(RPCGuaranteeType.RPCGuaranteedOrdered, RPCDirection.RPCDirAny)
        { Functor = new FunctorDecl<TNLConnection>("rpcMsgGuaranteedOrdered_remote", new[] { typeof(uint), typeof(ByteBuffer) }); }
        public override bool CheckClassType(object obj) { return (obj as TNLConnection) != null; }
        public override NetClassRep GetClassRep() { return DynClassRep; }
    }

    private class RPCMsgNonGuaranteed : RPCEvent
    {
        public static NetClassRepInstance<RPCMsgNonGuaranteed> DynClassRep;
        public RPCMsgNonGuaranteed()
            : base(RPCGuaranteeType.RPCUnguaranteed, RPCDirection.RPCDirAny)
        { Functor = new FunctorDecl<TNLConnection>("rpcMsgNonGuaranteed_remote", new[] { typeof(uint), typeof(ByteBuffer) }); }
        public override bool CheckClassType(object obj) { return (obj as TNLConnection) != null; }
        public override NetClassRep GetClassRep() { return DynClassRep; }
    }

    private class RPCMsgGuaranteedFragmented : RPCEvent
    {
        public static NetClassRepInstance<RPCMsgGuaranteedFragmented> DynClassRep;
        public RPCMsgGuaranteedFragmented()
            : base(RPCGuaranteeType.RPCGuaranteed, RPCDirection.RPCDirAny)
        { Functor = new FunctorDecl<TNLConnection>("rpcMsgGuaranteedFragmented_remote", new[] { typeof(uint), typeof(ushort), typeof(ushort), typeof(ushort), typeof(ByteBuffer) }); }
        public override bool CheckClassType(object obj) { return (obj as TNLConnection) != null; }
        public override NetClassRep GetClassRep() { return DynClassRep; }
    }

    private class RPCMsgGuaranteedOrderedFragmented : RPCEvent
    {
        public static NetClassRepInstance<RPCMsgGuaranteedOrderedFragmented> DynClassRep;
        public RPCMsgGuaranteedOrderedFragmented()
            : base(RPCGuaranteeType.RPCGuaranteedOrdered, RPCDirection.RPCDirAny)
        { Functor = new FunctorDecl<TNLConnection>("rpcMsgGuaranteedOrderedFragmented_remote", new[] { typeof(uint), typeof(ushort), typeof(ushort), typeof(ushort), typeof(ByteBuffer) }); }
        public override bool CheckClassType(object obj) { return (obj as TNLConnection) != null; }
        public override NetClassRep GetClassRep() { return DynClassRep; }
    }

    private class RPCMsgNonGuaranteedFragmented : RPCEvent
    {
        public static NetClassRepInstance<RPCMsgNonGuaranteedFragmented> DynClassRep;
        public RPCMsgNonGuaranteedFragmented()
            : base(RPCGuaranteeType.RPCUnguaranteed, RPCDirection.RPCDirAny)
        { Functor = new FunctorDecl<TNLConnection>("rpcMsgNonGuaranteedFragmented_remote", new[] { typeof(uint), typeof(ushort), typeof(ushort), typeof(ushort), typeof(ByteBuffer) }); }
        public override bool CheckClassType(object obj) { return (obj as TNLConnection) != null; }
        public override NetClassRep GetClassRep() { return DynClassRep; }
    }
    #endregion
}

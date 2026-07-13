using TNL.Entities;
using TNL.Types;
using TNL.Utils;

namespace AutoCore.Game.TNL.Ghost;

using AutoCore.Game.Entities;
using AutoCore.Game.CloneBases;

public class GhostVehicle : GhostObject
{
    private static NetClassRepInstance<GhostVehicle> _dynClassRep;

    public const ulong AttributeMask    = 0x0000200000ul;
    public const ulong ClanMask         = 0x0000400000ul;
    public const ulong HardpointMask    = 0x0000800000ul;
    public const ulong PetCBIDMask      = 0x0001000000ul;
    public const ulong ShieldMaxMask    = 0x0002000000ul;
    public const ulong ShieldMask       = 0x0004000000ul;
    public const ulong PowerMask        = 0x0008000000ul;
    public const ulong GMMask           = 0x0010000000ul;
    public const ulong HeatMask         = 0x0020000000ul;
    public const ulong ChangeArmor      = 0x0040000000ul;
    public const ulong StateMask        = 0x0080000000ul;
    public const ulong WheelSetMask     = 0x0100000000ul;

    public const ulong FrontWeaponMask  = 0x0400000000ul;
    public const ulong TurretWeaponMask = 0x0800000000ul;
    public const ulong RearWeaponMask   = 0x1000000000ul;
    public const ulong MeleeWeaponMask  = 0x2000000000ul;
    public const ulong OrnamentMask     = 0x4000000000ul;

    public override NetClassRep GetClassRep()
    {
        return _dynClassRep;
    }

    public new static void RegisterNetClassReps()
    {
        ImplementNetObject(out _dynClassRep);
    }

    public GhostVehicle()
    {
        UpdatePriorityScalar = 1.0f;
    }

    public override void SetParent(ClonedObjectBase parent)
    {
        base.SetParent(parent);

        if (parent == null || parent.GetAsVehicle() == null)
            return;

        var vehParent = parent.GetAsVehicle();
        var superCharacter = parent.GetSuperCharacter(false);

        // TODO?
    }

    public override ulong PackUpdate(GhostConnection connection, ulong updateMask, BitStream stream)
    {
        if (Parent == null)
            throw new Exception("Missing parent for GhostVehicle!");

        var ret = 0ul;

        var parentVehicle = Parent.GetAsVehicle();
        var superCharacter = Parent.GetSuperCharacter(false);
        var owner = parentVehicle.Owner;

        if (PIsInitialUpdate)
        {
            PackCommon(stream);

            stream.Write(parentVehicle.PrimaryColor);
            stream.Write(parentVehicle.SecondaryColor);

            stream.WriteFlag(!Parent.Map.MapData.ContinentObject.IsTown); // IsActive

            stream.Write(parentVehicle.Trim);

            if (stream.WriteFlag(parentVehicle.SpeedAdd != 1.0f)) // SpeedAdd
            {
                stream.WriteBits(32, BitConverter.GetBytes(parentVehicle.SpeedAdd));
            }

            if (stream.WriteFlag(parentVehicle.BrakesMaxTorqueFrontMultiplier != 1.0f))
            {
                stream.WriteBits(32, BitConverter.GetBytes(parentVehicle.BrakesMaxTorqueFrontMultiplier));
            }

            if (stream.WriteFlag(parentVehicle.BrakesMaxTorqueRearAdjustMultiplier != 1.0f))
            {
                stream.WriteBits(32, BitConverter.GetBytes(parentVehicle.BrakesMaxTorqueRearAdjustMultiplier));
            }

            if (stream.WriteFlag(parentVehicle.SteeringMaxAngleMultiplier != 1.0f))
            {
                stream.WriteBits(32, BitConverter.GetBytes(parentVehicle.SteeringMaxAngleMultiplier));
            }

            if (stream.WriteFlag(parentVehicle.SteeringFullSpeedLimitMultiplier != 1.0f))
            {
                stream.WriteBits(32, BitConverter.GetBytes(parentVehicle.SteeringFullSpeedLimitMultiplier));
            }

            if (stream.WriteFlag(parentVehicle.AVDCollisionSpinDampeningMultiplier != 1.0f))
            {
                stream.WriteBits(32, BitConverter.GetBytes(parentVehicle.AVDCollisionSpinDampeningMultiplier));
            }

            if (stream.WriteFlag(parentVehicle.AVDNormalSpinDampeningMultiplier != 1.0f))
            {
                stream.WriteBits(32, BitConverter.GetBytes(parentVehicle.AVDNormalSpinDampeningMultiplier));
            }

            if (stream.WriteFlag(false)) // TODO
            {
                stream.WriteInt(0, 18); // CoidCurrentPathID
                stream.WriteBits(32, BitConverter.GetBytes(0)); // ExtraPathId
                stream.WriteFlag(false); // PathReversing
                stream.WriteFlag(false); // PathIsRoad
                stream.WriteBits(32, BitConverter.GetBytes(0)); // PatrolDistance
            }

            // A template-spawned AI vehicle carries its tVehicleTemplate index here; the client stamps it onto
            // vehicle+0x14c and re-derives the template's name + visuals (e.g. #580 = "Armsman 'Gunny' Sioux").
            if (stream.WriteFlag(parentVehicle.TemplateId != -1)) // TemplateId != -1
            {
                stream.WriteInt((uint)parentVehicle.TemplateId, 20); // TemplateId
            }

            if (stream.WriteFlag(false)) // CoidSpawnOwner != -1
            {
                stream.WriteInt(0, 20); // CoidSpawnOwner
            }

            stream.WriteBits(8, BitConverter.GetBytes(0)); // trick count

            for (var i = 0; i < 0; ++i)
                stream.WriteBits(16, BitConverter.GetBytes(0)); // trick id

            stream.WriteFlag(false); // IsTrailer

            if (stream.WriteFlag(owner != null)) // CurrentOwner
            {
                stream.Write(owner.ObjectId.Coid); // CurrentOwner coid
                stream.WriteFlag(owner.ObjectId.Global); // CurrentOwner global
                stream.WriteInt((uint)owner.CBID, 20); // CurrentOwner CBID

                var characterOwner = owner.GetAsCharacter();

                if (stream.WriteFlag(characterOwner != null))
                {
                    stream.WriteString(characterOwner.Name, 17);
                    stream.WriteString(characterOwner.ClanName, 51);
                    stream.Write(characterOwner.Level);
                    stream.WriteFlag(false); // IsPossessingCreature
                    stream.WriteString(parentVehicle.Name, 33);
                    stream.WriteInt((uint)characterOwner.HeadId, 16);
                    stream.WriteInt((uint)characterOwner.BodyId, 16);
                    stream.WriteInt((uint)characterOwner.HeadDetail1, 16);
                    stream.WriteInt((uint)characterOwner.HeadDetail2, 16);
                    stream.WriteInt((uint)characterOwner.MouthId, 16);
                    stream.WriteInt((uint)characterOwner.EyesId, 16);
                    stream.WriteInt((uint)characterOwner.HelmetId, 16);
                    stream.WriteInt((uint)characterOwner.HairId, 16);
                }
                else
                {
                    if (stream.WriteFlag(false)) // EnhancementID != -1
                        stream.WriteInt(0, 20); // EnhancementID

                    if (stream.WriteFlag(false)) // CoidOnUseTrigger != -1
                        stream.WriteInt(0, 20); // CoidOnUseTrigger

                    if (stream.WriteFlag(false)) // CoidOnUseReaction != -1
                        stream.WriteInt(0, 20); // CoidOnUseReaction

                    if (stream.WriteFlag(false)) // CreatureSummoner coid != -1
                    {
                        stream.WriteBits(64, BitConverter.GetBytes((long)0)); // CreatureSummoner coid
                        stream.WriteFlag(false); // CreatureSummoner coid global
                    }

                    stream.WriteFlag(false); // DoesntCountAsSummon
                    stream.WriteBits(8, BitConverter.GetBytes(0)); // Level
                    stream.WriteFlag(false); // IsElite
                }
            }

            ret = 0x80;
        }
        else
        {
            if (stream.WriteFlag((updateMask & SkillsMask) != 0))
            {
                if (stream.WriteFlag(false)) // Has Owner Skills
                    PackSkills(stream, owner);

                PackSkills(stream, parentVehicle);
            }
        }

        // Null-guard: a dynamically-spawned vehicle (Create reaction) may have no WheelSet yet.
        // Without this, a null WheelSet NullRefs here on the ghost tick and crashes the server.
        if (stream.WriteFlag((updateMask & WheelSetMask) != 0 && parentVehicle.WheelSet != null))
        {
            stream.WriteInt((uint)parentVehicle.WheelSet.CBID, 20);
            stream.Write(parentVehicle.WheelSet.ObjectId.Coid);
            stream.WriteFlag(parentVehicle.WheelSet.ObjectId.Global);
        }

        if (stream.WriteFlag((updateMask & FrontWeaponMask) != 0) && stream.WriteFlag(parentVehicle.WeaponFront != null))
        {
            stream.WriteInt((uint)parentVehicle.WeaponFront.CBID, 20);
            stream.Write(parentVehicle.WeaponFront.ObjectId.Coid);
            stream.WriteFlag(parentVehicle.WeaponFront.ObjectId.Global);
        }

        if (stream.WriteFlag((updateMask & TurretWeaponMask) != 0) && stream.WriteFlag(parentVehicle.WeaponTurret != null))
        {
            stream.WriteInt((uint)parentVehicle.WeaponTurret.CBID, 20);
            stream.Write(parentVehicle.WeaponTurret.ObjectId.Coid);
            stream.WriteFlag(parentVehicle.WeaponTurret.ObjectId.Global);
        }

        if (stream.WriteFlag((updateMask & RearWeaponMask) != 0) && stream.WriteFlag(parentVehicle.WeaponRear != null))
        {
            stream.WriteInt((uint)parentVehicle.WeaponRear.CBID, 20);
            stream.Write(parentVehicle.WeaponRear.ObjectId.Coid);
            stream.WriteFlag(parentVehicle.WeaponRear.ObjectId.Global);
        }

        if (stream.WriteFlag((updateMask & MeleeWeaponMask) != 0) && stream.WriteFlag(parentVehicle.WeaponMelee != null))
        {
            stream.WriteInt((uint)parentVehicle.WeaponMelee.CBID, 20);
            stream.Write(parentVehicle.WeaponMelee.ObjectId.Coid);
            stream.WriteFlag(parentVehicle.WeaponMelee.ObjectId.Global);
        }

        if (stream.WriteFlag((updateMask & OrnamentMask) != 0) && stream.WriteFlag(parentVehicle.Ornament != null))
        {
            stream.WriteInt((uint)parentVehicle.Ornament.CBID, 20);
            stream.Write(parentVehicle.Ornament.ObjectId.Coid);
            stream.WriteFlag(parentVehicle.Ornament.ObjectId.Global);
        }

        if (stream.WriteFlag((updateMask & ChangeArmor) != 0) && stream.WriteFlag(parentVehicle.Armor != null)) // TODO
        {
            stream.WriteInt((uint)parentVehicle.Armor.CBID, 20);
            stream.Write(parentVehicle.Armor.ObjectId.Coid);
            stream.WriteFlag(parentVehicle.Armor.ObjectId.Global);
            stream.Write(parentVehicle.Armor.CloneBaseArmor.ArmorSpecific.Resistances.Damage[0]);
            stream.Write(parentVehicle.Armor.CloneBaseArmor.ArmorSpecific.Resistances.Damage[1]);
            stream.Write(parentVehicle.Armor.CloneBaseArmor.ArmorSpecific.Resistances.Damage[2]);
            stream.Write(parentVehicle.Armor.CloneBaseArmor.ArmorSpecific.Resistances.Damage[3]);
            stream.Write(parentVehicle.Armor.CloneBaseArmor.ArmorSpecific.Resistances.Damage[4]);
            stream.Write(parentVehicle.Armor.CloneBaseArmor.ArmorSpecific.Resistances.Damage[5]);
        }

        if (stream.WriteFlag((updateMask & GMMask) != 0 && superCharacter != null))
        {
            stream.WriteInt(superCharacter.GMLevel, 4);
        }

        if (stream.WriteFlag((updateMask & ClanMask) != 0 && false)) // TODO
        {
            stream.WriteBits(32, BitConverter.GetBytes(0)); // ClanId
            stream.WriteBits(32, BitConverter.GetBytes(0)); // ClanRank
            stream.WriteString("", 51); // ClanName
        }

        if (stream.WriteFlag((updateMask & PetCBIDMask) != 0 && false)) // TODO
        {
            stream.WriteBits(16, BitConverter.GetBytes(0)); // Pet CBID
        }

        if (stream.WriteFlag((updateMask & MurdererMask) != 0)) // TODO
        {
            stream.WriteBits(64, BitConverter.GetBytes((long)0)); // Coid murderer
        }

        if (stream.WriteFlag((updateMask & HealthMask) != 0))
        {
            stream.WriteInt((uint)Math.Max(Parent.GetCurrentHP(), 0), 18);
            stream.WriteFlag(Parent.GetIsCorpse());
        }

        if (stream.WriteFlag((updateMask & HealthMaxMask) != 0))
        {
            stream.WriteInt((uint)Math.Max(Parent.GetMaximumHP(), 0), 18);
        }

        if (stream.WriteFlag((updateMask & StateMask) != 0 && false)) // TODO
        {
            stream.WriteBits(8, BitConverter.GetBytes(0)); // AI State if owner is creature
        }

        if (stream.WriteFlag((updateMask & PositionMask) != 0))
        {
            stream.Write(parentVehicle.Position.X);
            stream.Write(parentVehicle.Position.Y);
            stream.Write(parentVehicle.Position.Z);

            stream.Write(parentVehicle.Rotation.X);
            stream.Write(parentVehicle.Rotation.Y);
            stream.Write(parentVehicle.Rotation.Z);
            stream.Write(parentVehicle.Rotation.W);

            // Velocity + angular velocity are written UNCONDITIONALLY here (the client's vehicle unpack
            // expects exactly 3+3 floats — flagging them misaligns the stream and the client drops on
            // its first vehicle ghost update). NOTE: even though these carry the real server velocity,
            // the booster's +0x40 read stays zero for the LOCAL player — so the dead-velocity cause is
            // NOT this wire field; it's how the client applies (or ignores) own-car ghost velocity.
            stream.Write(parentVehicle.Velocity.X);
            stream.Write(parentVehicle.Velocity.Y);
            stream.Write(parentVehicle.Velocity.Z);

            stream.Write(parentVehicle.AngularVelocity.X);
            stream.Write(parentVehicle.AngularVelocity.Y);
            stream.Write(parentVehicle.AngularVelocity.Z);

            // Firing MUST be byte #1, VehicleFlags byte #2. The client unpack (GhostVehicle::unpackUpdate
            // @0x005F7720) reads the first flag byte as the weapon-hardpoint enable set (drives the SetFiring
            // loop over the +0x260 weapons) and the second byte as handbrake(bit0)/corpse(bit2). Writing
            // VehicleFlags first mis-delivered Firing&1 (the front-fire bit) into the +0x61C handbrake input
            // (calcWheelTorque @0x00598040 then halves rear torque) — path NPCs "drove with the brakes on".
            stream.Write(parentVehicle.Firing);
            stream.Write((byte)parentVehicle.VehicleFlags);

            stream.WriteSignedFloat(parentVehicle.Acceleration, 6);
            stream.WriteSignedFloat(parentVehicle.Steering, 6);

            stream.Write(parentVehicle.WantedTurretDirection);
        }

        if (stream.WriteFlag((updateMask & TargetMask) != 0))
        {
            if (Parent.Target != null)
            {
                stream.Write(Parent.Target.ObjectId.Coid);
                stream.WriteFlag(Parent.Target.ObjectId.Global);
            }
            else
            {
                stream.Write((long)0);
                stream.WriteFlag(false);
            }
        }

        if (stream.WriteFlag(superCharacter != null && (updateMask & AttributeMask) != 0))
        {
            stream.WriteBits(32, BitConverter.GetBytes(0)); // AttribCombat
            stream.WriteBits(32, BitConverter.GetBytes(0)); // AttribPerception
            stream.WriteBits(32, BitConverter.GetBytes(0)); // AttribTech
            stream.WriteBits(32, BitConverter.GetBytes(0)); // AttribTheory
        }

        if (stream.WriteFlag((updateMask & HeatMask) != 0))
        {
            // CURRENT heat — the client derives MAX itself from the powerplant (CalculateMaximumHeat). Sending
            // max here (the old bug) made the client read heat==max => permanent near-overheat.
            stream.WriteBits(32, BitConverter.GetBytes(parentVehicle.Heat));
        }

        if (stream.WriteFlag((updateMask & ShieldMaxMask) != 0))
        {
            stream.WriteBits(32, BitConverter.GetBytes(parentVehicle.MaxShield));
        }

        if (stream.WriteFlag((updateMask & ShieldMask) != 0))
        {
            stream.WriteBits(32, BitConverter.GetBytes(parentVehicle.Shield));
        }

        if (stream.WriteFlag((updateMask & PowerMask) != 0))
        {
            // CURRENT power — the client derives MAX itself from the powerplant (PowerMaximum). Sending max
            // here (the old bug) made the power bar frozen-full and unable to drain.
            stream.WriteBits(32, BitConverter.GetBytes(parentVehicle.Power));
        }

        if (stream.WriteFlag((updateMask & TokenMask) != 0))
        {
            stream.WriteFlag(false); // GivesToken
        }

        return ret;
    }
}

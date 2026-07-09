using Microsoft.EntityFrameworkCore;

namespace AutoCore.Database.Char;

using AutoCore.Database.Char.Models;

public class CharContext : DbContext
{
    public static string ConnectionString { get; private set; }

    public DbSet<Account> Accounts { get; set; }
    public DbSet<CharacterData> Characters { get; set; }
    public DbSet<CharacterStats> CharacterStats { get; set; }
    public DbSet<CharacterExploration> CharacterExplorations { get; set; }
    public DbSet<CharacterSocial> CharacterSocials { get; set; }
    public DbSet<VehicleData> Vehicles { get; set; }
    public DbSet<Clan> Clans { get; set; }
    public DbSet<ClanMember> ClanMembers { get; set; }
    public DbSet<SimpleObjectData> SimpleObjects { get; set; }

    public CharContext()
    {
    }

    public static void InitializeConnectionString(string connectionString)
    {
        if (string.IsNullOrEmpty(connectionString))
            throw new ArgumentNullException(nameof(connectionString));

        if (!string.IsNullOrEmpty(ConnectionString))
            throw new ArgumentException("The data source is already set up for the CharContext!", nameof(connectionString));

        ConnectionString = connectionString;
    }

    public static void EnsureCreated()
    {
        using var context = new CharContext();
        context.Database.EnsureCreated();

        // EnsureCreated() does NOT add new tables to an already-existing database, so tables added
        // after the DB was first created must be provisioned by hand. Idempotent + dialect-neutral
        // (valid on both SQLite and MySQL), so it is safe to run on every boot.
        context.Database.ExecuteSqlRaw(
            @"CREATE TABLE IF NOT EXISTS character_stats (
                CharacterCoid BIGINT NOT NULL PRIMARY KEY,
                Currency BIGINT NOT NULL DEFAULT 0,
                Experience INT NOT NULL DEFAULT 0,
                CurrentMana SMALLINT NOT NULL DEFAULT 100,
                MaxMana SMALLINT NOT NULL DEFAULT 100,
                AttributeTech SMALLINT NOT NULL DEFAULT 1,
                AttributeCombat SMALLINT NOT NULL DEFAULT 1,
                AttributeTheory SMALLINT NOT NULL DEFAULT 1,
                AttributePerception SMALLINT NOT NULL DEFAULT 1,
                AttributePoints SMALLINT NOT NULL DEFAULT 0,
                SkillPoints SMALLINT NOT NULL DEFAULT 0,
                ResearchPoints SMALLINT NOT NULL DEFAULT 0
            )");

        // simple_object.Coid is the single source of every character/vehicle/module identity we mint
        // (see CharacterSelectionManager.CreateNewCharacter). Its raw AUTOINCREMENT sequence started
        // at 1, so freshly created characters land on small coids (e.g. 169-175) that can collide with
        // coids baked into the original map data itself (static props, decorations - e.g. map 707 has a
        // decorative rock at coid 170, the exact coid a test character's vehicle also received). The
        // client has no way to disambiguate two different objects sharing one coid, so whichever the
        // reaction/lookup system resolves can be the wrong one (root cause of the boost-pad velocity
        // bug: it read a static rock's permanently-zero velocity instead of the driven vehicle's real
        // one). Reserve a coid floor safely above anything map data uses (reaction/trigger coids seen
        // this session already reach ~18000) so newly minted coids can never collide again. Only raises
        // the sequence (never lowers it), so safe to run on every boot and a no-op once usage passes it.
        const long simpleObjectCoidFloor = 10_000_000;
        context.Database.ExecuteSqlRaw(
            $"UPDATE sqlite_sequence SET seq = {simpleObjectCoidFloor} WHERE name = 'simple_object' AND seq < {simpleObjectCoidFloor}");
        context.Database.ExecuteSqlRaw(
            $"INSERT INTO sqlite_sequence (name, seq) SELECT 'simple_object', {simpleObjectCoidFloor} WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = 'simple_object')");
    }

    protected override void OnConfiguring(DbContextOptionsBuilder options) => DatabaseConnection.Configure(options, ConnectionString);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<CharacterExploration>().HasKey(ce => new { ce.CharacterCoid, ce.ContinentId });
        modelBuilder.Entity<CharacterSocial>().HasKey(cs => new { cs.CharacterCoid, cs.TargetCoid });
        modelBuilder.Entity<ClanMember>().HasKey(cm => new { cm.ClanId, cm.CharacterCoid });
    }
}

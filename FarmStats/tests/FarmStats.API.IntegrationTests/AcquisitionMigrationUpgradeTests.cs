using FarmStats.API.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace FarmStats.API.IntegrationTests;

public sealed class AcquisitionMigrationUpgradeTests
{
    private const string WeightsMigration = "20261127194200_AddAnimalWeightMeasurements";
    private const string AcquisitionMigration = "20261128031023_AddAnimalAcquisition";

    [Fact]
    public async Task AcquisitionMigrationUpgradePreservesBaselineDataAndSchema()
    {
        await using var postgres = new PostgreSqlBuilder()
            .WithImage("postgres:17-alpine")
            .Build();
        await postgres.StartAsync();

        var options = new DbContextOptionsBuilder<FarmStatsDbContext>()
            .UseNpgsql(postgres.GetConnectionString())
            .Options;

        await using var db = new FarmStatsDbContext(options);
        await using var connection = new NpgsqlConnection(postgres.GetConnectionString());
        await connection.OpenAsync();

        async Task Execute(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        async Task<string> Scalar(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            return (await command.ExecuteScalarAsync())!.ToString()!;
        }

        var migrator = db.GetService<IMigrator>();

        // 1. Apply migrations through weight measurements (baseline)
        await Execute(migrator.GenerateScript("0", WeightsMigration));

        // Verify baseline migration applied, acquisition migration NOT applied
        var appliedAfterBaseline = await db.Database.GetAppliedMigrationsAsync();
        Assert.Contains(WeightsMigration, appliedAfterBaseline);
        Assert.DoesNotContain(AcquisitionMigration, appliedAfterBaseline);

        // Verify AnimalAcquisitions table does NOT exist yet
        var acquisitionTableExists = await Scalar("""
            SELECT count(*) FROM information_schema.tables
            WHERE table_schema = 'public' AND table_name = 'AnimalAcquisitions'
        """);
        Assert.Equal("0", acquisitionTableExists);

        // 2. Seed representative baseline data
        var speciesId = Guid.NewGuid();
        var breedId = Guid.NewGuid();
        var areaId = Guid.NewGuid();
        var animalId1 = Guid.NewGuid();
        var animalId2 = Guid.NewGuid();
        var animalRevision1 = Guid.NewGuid();
        var animalRevision2 = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var historyId = Guid.NewGuid();
        var weightId = Guid.NewGuid();

        // Species, Breed, Area
        await Execute($"""
            INSERT INTO "Species" ("Id", "Name")
            VALUES ('{speciesId}', 'Upgrade Test Species');
            INSERT INTO "Breeds" ("Id", "Name", "SpeciesId")
            VALUES ('{breedId}', 'Upgrade Test Breed', '{speciesId}');
            INSERT INTO "Areas" ("Id", "Name")
            VALUES ('{areaId}', 'Upgrade Test Area');
        """);

        // Animal 1 - individual
        await Execute($"""
            INSERT INTO "Animals" ("Id", "Name", "SpeciesId", "BreedId", "AreaId", "Quantity", "Sex", "ReferenceId", "Color", "Birthdate",
                "TrackingType", "Status", "StatusEffectiveDate", "StatusNotes", "Revision", "DeletedAtUtc", "DeletionReason", "DeletionNotes")
            VALUES ('{animalId1}', 'Individual Animal', '{speciesId}', '{breedId}', '{areaId}', 1, 1, 'ref-individual', 'brown', '2020-01-02',
                1, 0, NULL, NULL, '{animalRevision1}', NULL, NULL, NULL);
        """);

        // Animal 2 - group
        await Execute($"""
            INSERT INTO "Animals" ("Id", "Name", "SpeciesId", "BreedId", "AreaId", "Quantity", "Sex", "ReferenceId", "Color", "Birthdate",
                "TrackingType", "Status", "StatusEffectiveDate", "StatusNotes", "Revision", "DeletedAtUtc", "DeletionReason", "DeletionNotes")
            VALUES ('{animalId2}', 'Group Animal', '{speciesId}', '{breedId}', '{areaId}', 5, 0, 'ref-group', 'white', '2021-03-15',
                2, 0, NULL, NULL, '{animalRevision2}', NULL, NULL, NULL);
        """);

        // Seed note for animal 1
        await Execute($"""
            INSERT INTO "AnimalNotes" ("Id", "AnimalId", "Text", "EffectiveDate", "RecordedAtUtc", "ActorUserId")
            VALUES ('{noteId}', '{animalId1}', 'Baseline note before upgrade', '2023-06-15', '2023-06-15 12:00:00+00', NULL);
        """);

        // Seed lifecycle history for animal 1
        await Execute($"""
            INSERT INTO "AnimalHistory" ("Id", "AnimalId", "EventType", "EffectiveDate", "RecordedAtUtc", "ActorUserId", "Notes",
                "PreviousQuantity", "NewQuantity", "QuantityDelta", "QuantityEventType", "PreviousStatus", "NewStatus")
            VALUES ('{historyId}', '{animalId1}', 0, '2023-01-01', '2023-01-01 12:00:00+00', NULL, 'Created', NULL, NULL, NULL, NULL, NULL, 0);
        """);

        // Seed weight measurement for animal 1
        await Execute($"""
            INSERT INTO "AnimalWeightMeasurements" ("Id", "AnimalId", "Value", "Unit", "MeasurementDate", "RecordedAtUtc", "ActorUserId")
            VALUES ('{weightId}', '{animalId1}', 150.5, 0, '2023-06-01', '2023-06-01 10:00:00+00', NULL);
        """);

        // Capture seeded values for later comparison
        var seededAnimal1Name = await Scalar($"""SELECT "Name" FROM "Animals" WHERE "Id" = '{animalId1}'""");
        var seededAnimal1Revision = await Scalar($"""SELECT "Revision" FROM "Animals" WHERE "Id" = '{animalId1}'""");
        var seededAnimal2Name = await Scalar($"""SELECT "Name" FROM "Animals" WHERE "Id" = '{animalId2}'""");
        var seededAnimal2Revision = await Scalar($"""SELECT "Revision" FROM "Animals" WHERE "Id" = '{animalId2}'""");
        var seededNoteText = await Scalar($"""SELECT "Text" FROM "AnimalNotes" WHERE "Id" = '{noteId}'""");
        var seededHistoryCount = await Scalar($"""SELECT count(*) FROM "AnimalHistory" WHERE "AnimalId" = '{animalId1}'""");
        var seededWeightCount = await Scalar($"""SELECT count(*) FROM "AnimalWeightMeasurements" WHERE "AnimalId" = '{animalId1}'""");
        var seededWeightValue = await Scalar($"""SELECT "Value" FROM "AnimalWeightMeasurements" WHERE "Id" = '{weightId}'""");

        // 3. Apply the acquisition migration
        await Execute(migrator.GenerateScript(WeightsMigration, AcquisitionMigration));

        // 4. Verify acquisition migration applied
        var appliedAfterAcquisition = await db.Database.GetAppliedMigrationsAsync();
        Assert.Contains(WeightsMigration, appliedAfterAcquisition);
        Assert.Contains(AcquisitionMigration, appliedAfterAcquisition);

        // 5. Verify AnimalAcquisitions table exists and is empty (no backfill)
        var acquisitionTableAfter = await Scalar("""
            SELECT count(*) FROM information_schema.tables
            WHERE table_schema = 'public' AND table_name = 'AnimalAcquisitions'
        """);
        Assert.Equal("1", acquisitionTableAfter);

        var acquisitionRowCount = await Scalar("SELECT count(*) FROM \"AnimalAcquisitions\"");
        Assert.Equal("0", acquisitionRowCount);

        // 6. Verify schema: columns, nullability, unique index, restrictive FK, check constraints
        var columns = await Scalar("""
            SELECT string_agg(column_name || ':' || is_nullable || ':' || data_type, ',' ORDER BY ordinal_position)
            FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 'AnimalAcquisitions'
        """);
        Assert.Contains("Id:NO:uuid", columns);
        Assert.Contains("AnimalId:NO:uuid", columns);
        Assert.Contains("AcquisitionType:NO:integer", columns);
        Assert.Contains("AcquisitionDate:YES:date", columns); // nullable
        Assert.Contains("Source:YES:character varying", columns); // nullable
        Assert.Contains("Notes:YES:character varying", columns); // nullable
        Assert.Contains("RecordedAtUtc:NO:timestamp with time zone", columns);

        // Unique index on AnimalId
        var uniqueIndex = await Scalar("""
            SELECT count(*) FROM pg_indexes
            WHERE schemaname = 'public' AND tablename = 'AnimalAcquisitions'
              AND indexname = 'IX_AnimalAcquisitions_AnimalId' AND indexdef LIKE '%UNIQUE%'
        """);
        Assert.Equal("1", uniqueIndex);

        // Restrictive FK to Animals
        var fkRestrict = await Scalar("""
            SELECT count(*) FROM information_schema.table_constraints tc
            JOIN information_schema.key_column_usage kcu ON tc.constraint_name = kcu.constraint_name
            WHERE tc.table_schema = 'public' AND tc.table_name = 'AnimalAcquisitions'
              AND tc.constraint_type = 'FOREIGN KEY' AND kcu.column_name = 'AnimalId'
              AND tc.constraint_name = 'FK_AnimalAcquisitions_Animals_AnimalId'
        """);
        Assert.Equal("1", fkRestrict);

        // Check constraints
        var checkConstraints = await Scalar("""
            SELECT count(*) FROM information_schema.check_constraints cc
            JOIN information_schema.constraint_column_usage ccu ON cc.constraint_name = ccu.constraint_name
            WHERE ccu.table_schema = 'public' AND ccu.table_name = 'AnimalAcquisitions'
              AND cc.constraint_name IN (
                'CK_AnimalAcquisitions_AcquisitionType_Allowed',
                'CK_AnimalAcquisitions_Notes_NotEmpty',
                'CK_AnimalAcquisitions_Source_NotEmpty'
              )
        """);
        Assert.Equal("3", checkConstraints);

        // 7. Verify NO ActorUserId column (not in acquisition migration)
        var hasActorUserId = await Scalar("""
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 'AnimalAcquisitions'
              AND column_name = 'ActorUserId'
        """);
        Assert.Equal("0", hasActorUserId);

        // 8. Verify NO CURRENT_DATE constraint on AcquisitionDate
        var hasCurrentDateDefault = await Scalar("""
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 'AnimalAcquisitions'
              AND column_name = 'AcquisitionDate' AND column_default IS NOT NULL
        """);
        Assert.Equal("0", hasCurrentDateDefault);

        // 9. Verify seeded baseline data and Revisions preserved
        var animal1Name = await Scalar($"""SELECT "Name" FROM "Animals" WHERE "Id" = '{animalId1}'""");
        var animal1Revision = await Scalar($"""SELECT "Revision" FROM "Animals" WHERE "Id" = '{animalId1}'""");
        var animal2Name = await Scalar($"""SELECT "Name" FROM "Animals" WHERE "Id" = '{animalId2}'""");
        var animal2Revision = await Scalar($"""SELECT "Revision" FROM "Animals" WHERE "Id" = '{animalId2}'""");
        var noteText = await Scalar($"""SELECT "Text" FROM "AnimalNotes" WHERE "Id" = '{noteId}'""");
        var historyCount = await Scalar($"""SELECT count(*) FROM "AnimalHistory" WHERE "AnimalId" = '{animalId1}'""");
        var weightCount = await Scalar($"""SELECT count(*) FROM "AnimalWeightMeasurements" WHERE "AnimalId" = '{animalId1}'""");
        var weightValue = await Scalar($"""SELECT "Value" FROM "AnimalWeightMeasurements" WHERE "Id" = '{weightId}'""");

        Assert.Equal(seededAnimal1Name, animal1Name);
        Assert.Equal(seededAnimal1Revision, animal1Revision);
        Assert.Equal(seededAnimal2Name, animal2Name);
        Assert.Equal(seededAnimal2Revision, animal2Revision);
        Assert.Equal(seededNoteText, noteText);
        Assert.Equal(seededHistoryCount, historyCount);
        Assert.Equal(seededWeightCount, weightCount);
        Assert.Equal(seededWeightValue, weightValue);

        // 10. Verify valid acquisition can be inserted for seeded animal without changing unrelated data
        var newAcquisitionId = Guid.NewGuid();
        await Execute($"""
            INSERT INTO "AnimalAcquisitions" ("Id", "AnimalId", "AcquisitionType", "AcquisitionDate", "Source", "Notes", "RecordedAtUtc")
            VALUES ('{newAcquisitionId}', '{animalId1}', 1, '2024-01-15', 'Test Source', 'Test Notes', '2024-01-15 12:00:00+00');
        """);

        // Verify insertion succeeded
        var insertedCount = await Scalar("SELECT count(*) FROM \"AnimalAcquisitions\"");
        Assert.Equal("1", insertedCount);

        // Verify unrelated baseline data unchanged
        var animal1NameAfter = await Scalar($"""SELECT "Name" FROM "Animals" WHERE "Id" = '{animalId1}'""");
        var animal1RevisionAfter = await Scalar($"""SELECT "Revision" FROM "Animals" WHERE "Id" = '{animalId1}'""");
        var animal2NameAfter = await Scalar($"""SELECT "Name" FROM "Animals" WHERE "Id" = '{animalId2}'""");
        var animal2RevisionAfter = await Scalar($"""SELECT "Revision" FROM "Animals" WHERE "Id" = '{animalId2}'""");

        Assert.Equal(seededAnimal1Name, animal1NameAfter);
        Assert.Equal(seededAnimal1Revision, animal1RevisionAfter);
        Assert.Equal(seededAnimal2Name, animal2NameAfter);
        Assert.Equal(seededAnimal2Revision, animal2RevisionAfter);
    }
}
using System.Net;
using System.Net.Http.Json;
using FarmStats.API.Data;
using FarmStats.API.Data.Entities;
using FarmStats.API.Features.Animal.AddAnimal;
using FarmStats.API.Features.Animal.AddAnimalAcquisition;
using FarmStats.API.Features.Animal.AddSpecies;
using FarmStats.API.Features.Animal.GetAnimal;
using FarmStats.API.Features.Animal.GetAnimalAcquisition;
using FarmStats.API.Features.Animal.GetAnimals;
using FarmStats.API.Features.Animal.Lifecycle;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace FarmStats.API.IntegrationTests;

public sealed class AnimalAcquisitionTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder()
        .WithImage("postgres:17-alpine")
        .Build();

    private readonly SaveBarrier barrier = new();

    private WebApplicationFactory<AddAnimal> factory = null!;
    private HttpClient client = null!;
    private Guid speciesId;

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();

        factory = new WebApplicationFactory<AddAnimal>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");

                builder.UseSetting(
                    "ConnectionStrings:FarmStats",
                    postgres.GetConnectionString());

                builder.ConfigureServices(services =>
                    services.AddDbContext<FarmStatsDbContext>(options =>
                        options.AddInterceptors(barrier)));
            });

        client = factory.CreateClient();

        using var scope = factory.Services.CreateScope();

        await scope.ServiceProvider
            .GetRequiredService<FarmStatsDbContext>()
            .Database.MigrateAsync();

        var response = await client.PostAsJsonAsync(
            "/species",
            new { name = "Acquisition test species" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        speciesId = (await response.Content
            .ReadFromJsonAsync<AddSpeciesResponse>())!.Id;
    }

    public async Task DisposeAsync()
    {
        // Dispose barrier first to cancel any waiting participants
        // before tearing down the factory/client they depend on
        await barrier.DisposeAsync();

        client?.Dispose();

        if (factory is not null)
        {
            await factory.DisposeAsync();
        }

        await postgres.DisposeAsync();
    }

    // Bounded lifetime helper for coordinated race tests
    private sealed class CoordinatedRace : IAsyncDisposable
    {
        private readonly SaveBarrier _barrier;
        private readonly CancellationTokenSource _raceCts = new();
        private readonly List<Task<HttpResponseMessage>> _requestTasks = new();

        public CoordinatedRace(SaveBarrier barrier, TimeSpan deadline)
        {
            _barrier = barrier;
            _raceCts.CancelAfter(deadline);
        }

        public CancellationToken Token => _raceCts.Token;

        public void Arm(int expectedParticipants) => _barrier.Arm(expectedParticipants);

        public async Task<HttpResponseMessage[]> RunAsync(params Func<CancellationToken, Task<HttpResponseMessage>>[] requestFactories)
        {
            if (requestFactories.Length == 0)
            {
                return [];
            }

            // Start all requests with the race cancellation token
            foreach (var factory in requestFactories)
            {
                _requestTasks.Add(factory(_raceCts.Token));
            }

            // Wait for all to complete or deadline/cancellation
            var responses = await Task.WhenAll(_requestTasks);
            return responses;
        }

        // Start a request without awaiting completion (for abort-test scenarios)
        public void StartRequest(Func<CancellationToken, Task<HttpResponseMessage>> requestFactory)
        {
            _requestTasks.Add(requestFactory(_raceCts.Token));
        }

        public async Task<HttpResponseMessage[]> WaitForResponsesAsync()
        {
            if (_requestTasks.Count == 0)
            {
                return [];
            }
            return await Task.WhenAll(_requestTasks);
        }

        public async Task<HttpResponseMessage[]> RunWithBarrierAsync(int expectedParticipants, params Func<CancellationToken, Task<HttpResponseMessage>>[] requestFactories)
        {
            Arm(expectedParticipants);
            return await RunAsync(requestFactories);
        }

        public int Arrivals => _barrier.Arrivals;
        public IReadOnlyList<Guid> ParticipantContexts => _barrier.ParticipantContexts;

        public Task FirstArrivalSignal => _barrier.FirstArrivalSignal;

        public async Task WaitForFirstArrivalAsync(TimeSpan timeout)
        {
            await _barrier.FirstArrivalSignal.WaitAsync(timeout);
        }

        public void Cancel()
        {
            // Cancel both the race deadline and the barrier
            try { _raceCts.Cancel(); } catch { }
            _barrier.Cancel();
        }

        public async ValueTask DisposeAsync()
        {
            // 1. Cancel both request CTS and barrier FIRST
            try { _raceCts.Cancel(); } catch { }
            _barrier.Cancel();

            // 2. Await/observe all started request tasks
            if (_requestTasks.Count > 0)
            {
                try
                {
                    await Task.WhenAll(_requestTasks);
                }
                catch
                {
                    // Individual request exceptions are captured in the tasks themselves
                }
            }

            // 3. Dispose race CTS only. Barrier is owned by test class and disposed there.
            _raceCts.Dispose();
        }
    }

    private async Task<GetAnimalResponse> CreateAnimal(
        int trackingType,
        int quantity)
    {
        var response = await client.PostAsJsonAsync("/animal", new
        {
            name = "Test Animal",
            speciesId,
            trackingType,
            quantity,
            sex = 0
        });

        Assert.True(
            response.StatusCode == HttpStatusCode.Created,
            await response.Content.ReadAsStringAsync());

        var added = (await response.Content
            .ReadFromJsonAsync<AddAnimalResponse>())!;

        Assert.Equal(
            (AnimalTrackingType)trackingType,
            added.TrackingType);

        return (await client.GetFromJsonAsync<GetAnimalResponse>(
            $"/animal/{added.Id}"))!;
    }

    private async Task<GetAnimalResponse> CreateAndSetInactive(
        int trackingType,
        int quantity,
        AnimalStatus status)
    {
        var animal = await CreateAnimal(trackingType, quantity);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/status-changes",
            new
            {
                revision = animal.Revision,
                status = (int)status,
                effectiveDate = "2024-01-20",
                notes = "Status change"
            });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return (await client.GetFromJsonAsync<GetAnimalResponse>(
            $"/animal/{animal.Id}"))!;
    }

    private async Task<(Guid Id, Guid Revision)> CreateAndDelete(
        int trackingType,
        int quantity)
    {
        var animal = await CreateAnimal(trackingType, quantity);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/deletion",
            new
            {
                revision = animal.Revision,
                reason = AnimalDeletionReason.TestData
            });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var deleted = await response.Content
            .ReadFromJsonAsync<AnimalLifecycleResponse>();

        return (animal.Id, deleted!.Revision);
    }

    [Fact]
    public async Task CreateAcquisition_OmittedOnPostAnimal_NoRowCreated()
    {
        var response = await client.PostAsJsonAsync("/animal", new
        {
            name = "Test Animal No Acquisition",
            speciesId,
            trackingType = 1,
            quantity = 1,
            sex = 0
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var added = (await response.Content
            .ReadFromJsonAsync<AddAnimalResponse>())!;

        Assert.Null(added.Acquisition);

        var got = await client.GetFromJsonAsync<GetAnimalResponse>(
            $"/animal/{added.Id}");

        Assert.NotNull(got);
        Assert.Null(got!.Acquisition);

        var acqResponse = await client.GetAsync($"/animal/{added.Id}/acquisition");
        Assert.Equal(HttpStatusCode.NotFound, acqResponse.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_ActiveIndividual_Succeeds()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Local breeder",
                    notes = "Born on farm"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content
            .ReadFromJsonAsync<CreateAnimalAcquisitionResponse>();

        Assert.NotNull(created);
        Assert.Equal(animal.Id, created!.Id);
        Assert.NotEqual(animal.Revision, created.Revision);
        Assert.Equal(AnimalAcquisitionType.BornOnFarm, created.AcquisitionType);
        Assert.Equal(new DateOnly(2024, 1, 15), created.AcquisitionDate);
        Assert.Equal("Local breeder", created.Source);
        Assert.Equal("Born on farm", created.Notes);

        var got = await client.GetFromJsonAsync<GetAnimalAcquisitionResponse>(
            $"/animal/{animal.Id}/acquisition");

        Assert.NotNull(got);
        Assert.Equal(created.AcquisitionId, got!.Acquisition.Id);
        Assert.Equal(AnimalAcquisitionType.BornOnFarm, got.Acquisition.AcquisitionType);
    }

    [Fact]
    public async Task CreateAcquisition_ActiveGroup_Succeeds()
    {
        var animal = await CreateAnimal(2, 50);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 2,
                    acquisitionDate = "2024-01-15",
                    source = "Auction lot 42",
                    notes = "Purchased group"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content
            .ReadFromJsonAsync<CreateAnimalAcquisitionResponse>();

        Assert.NotNull(created);
        Assert.Equal(AnimalAcquisitionType.Purchased, created!.AcquisitionType);
    }

    [Fact]
    public async Task CreateAcquisition_InactiveIndividual_Succeeds()
    {
        var animal = await CreateAndSetInactive(1, 1, AnimalStatus.Sold);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 3,
                    acquisitionDate = "2023-06-15",
                    source = "Gift from neighbor",
                    notes = "Gifted animal"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content
            .ReadFromJsonAsync<CreateAnimalAcquisitionResponse>();

        Assert.NotNull(created);
        Assert.Equal(AnimalAcquisitionType.Gifted, created!.AcquisitionType);
    }

    [Fact]
    public async Task CreateAcquisition_InactiveGroup_Succeeds()
    {
        var animal = await CreateAndSetInactive(2, 10, AnimalStatus.Deceased);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 4,
                    acquisitionDate = "2023-01-10",
                    source = "Transfer from farm B",
                    notes = "Transferred in"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content
            .ReadFromJsonAsync<CreateAnimalAcquisitionResponse>();

        Assert.NotNull(created);
        Assert.Equal(AnimalAcquisitionType.TransferredIn, created!.AcquisitionType);
    }

    [Fact]
    public async Task CreateAcquisition_DeletedAnimal_Returns404()
    {
        var (animalId, revision) = await CreateAndDelete(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animalId}/acquisition",
            new
            {
                revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_MissingAnimal_Returns404()
    {
        var response = await client.PostAsJsonAsync(
            "/animal/00000000-0000-0000-0000-000000000001/acquisition",
            new
            {
                revision = Guid.NewGuid(),
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_MissingRevision_Returns400()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = Guid.Empty,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_ConcurrentWithAcquisition_Returns409ForOne()
    {
        var animal = await CreateAnimal(1, 1);

        await using var race = new CoordinatedRace(barrier, TimeSpan.FromSeconds(30));

        var responses = await race.RunWithBarrierAsync(2,
            ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/acquisition",
                new
                {
                    revision = animal.Revision,
                    acquisition = new
                    {
                        acquisitionType = 1,
                        acquisitionDate = "2024-01-15",
                        source = "First",
                        notes = "First"
                    }
                }, ct),
            ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/acquisition",
                new
                {
                    revision = animal.Revision,
                    acquisition = new
                    {
                        acquisitionType = 2,
                        acquisitionDate = "2024-01-15",
                        source = "Second",
                        notes = "Second"
                    }
                }, ct));

        Assert.Equal(2, race.Arrivals);
        Assert.Equal(2, race.ParticipantContexts.Distinct().Count());

        var okCount = responses.Count(r => r.StatusCode == HttpStatusCode.Created);
        var conflictCount = responses.Count(r => r.StatusCode == HttpStatusCode.Conflict);

        Assert.Equal(1, okCount);
        Assert.Equal(1, conflictCount);

        var got = await client.GetFromJsonAsync<GetAnimalAcquisitionResponse>(
            $"/animal/{animal.Id}/acquisition");

        Assert.NotNull(got);
    }

    [Fact]
    public async Task CreateAcquisition_StaleRevision_Returns409()
    {
        var animal = await CreateAnimal(1, 1);

        // Perform a successful intervening mutation to advance the revision
        var mutationResponse = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/notes",
            new
            {
                revision = animal.Revision,
                text = "Intervening note",
                effectiveDate = "2024-01-15"
            });

        Assert.Equal(HttpStatusCode.Created, mutationResponse.StatusCode);

        var current = await client.GetFromJsonAsync<GetAnimalResponse>(
            $"/animal/{animal.Id}");

        Assert.NotNull(current);
        Assert.NotEqual(animal.Revision, current!.Revision);

        // Now attempt acquisition with the stale original revision
        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision, // stale revision
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        // Verify no acquisition was persisted
        var got = await client.GetAsync($"/animal/{animal.Id}/acquisition");
        Assert.Equal(HttpStatusCode.NotFound, got.StatusCode);

        // Verify revision did not change again
        var after = await client.GetFromJsonAsync<GetAnimalResponse>(
            $"/animal/{animal.Id}");

        Assert.Equal(current!.Revision, after!.Revision);
    }

    [Fact]
    public async Task CreateAcquisition_DuplicateCurrentRevision_Returns409()
    {
        var animal = await CreateAnimal(1, 1);

        var response1 = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "First",
                    notes = "First"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response1.StatusCode);

        var current = await client.GetFromJsonAsync<GetAnimalResponse>(
            $"/animal/{animal.Id}");

        var response2 = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = current!.Revision,
                acquisition = new
                {
                    acquisitionType = 2,
                    acquisitionDate = "2024-01-16",
                    source = "Second",
                    notes = "Second"
                }
            });

        Assert.Equal(HttpStatusCode.Conflict, response2.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_InvalidType_Returns400()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 99,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_MissingType_Returns400()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_FutureDate_Returns400()
    {
        var animal = await CreateAnimal(1, 1);

        var futureDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = futureDate.ToString("yyyy-MM-dd"),
                    source = "Test",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_TodayDate_Succeeds()
    {
        var animal = await CreateAnimal(1, 1);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = today.ToString("yyyy-MM-dd"),
                    source = "Test",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_HistoricalDate_Succeeds()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2020-01-01",
                    source = "Test",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_SourceWhitespaceOnly_Returns400()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "   ",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_NotesWhitespaceOnly_Returns400()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "   "
                }
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_SourceTrimmed()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "  Local breeder  ",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content
            .ReadFromJsonAsync<CreateAnimalAcquisitionResponse>();

        Assert.Equal("Local breeder", created!.Source);
    }

    [Fact]
    public async Task CreateAcquisition_SourceMaxLength_Succeeds()
    {
        var animal = await CreateAnimal(1, 1);

        var longSource = new string('x', 2000);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = longSource,
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_SourceExceedsMaxLength_Returns400()
    {
        var animal = await CreateAnimal(1, 1);

        var longSource = new string('x', 2001);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = longSource,
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_NotesMaxLength_Succeeds()
    {
        var animal = await CreateAnimal(1, 1);

        var longNotes = new string('x', 2000);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = longNotes
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_NotesExceedsMaxLength_Returns400()
    {
        var animal = await CreateAnimal(1, 1);

        var longNotes = new string('x', 2001);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = longNotes
                }
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_EmptyUnknown_Returns400()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 0,
                    acquisitionDate = (DateOnly?)null,
                    source = (string?)null,
                    notes = (string?)null
                }
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_MeaningfulUnknown_Succeeds()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 0,
                    acquisitionDate = "2024-01-15",
                    source = (string?)null,
                    notes = (string?)null
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content
            .ReadFromJsonAsync<CreateAnimalAcquisitionResponse>();

        Assert.NotNull(created);
        Assert.Equal(AnimalAcquisitionType.Unknown, created!.AcquisitionType);
        Assert.Equal(new DateOnly(2024, 1, 15), created.AcquisitionDate);
    }

    [Fact]
    public async Task CreateAcquisition_MeaningfulUnknownWithSource_Succeeds()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 0,
                    acquisitionDate = (DateOnly?)null,
                    source = "Unknown source",
                    notes = (string?)null
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_MeaningfulUnknownWithNotes_Succeeds()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 0,
                    acquisitionDate = (DateOnly?)null,
                    source = (string?)null,
                    notes = "Some notes about unknown origin"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task CreateAcquisition_LegacyUnspecified_Succeeds()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider
            .GetRequiredService<FarmStatsDbContext>();

        var legacyAnimal = new Animal
        {
            Name = "Legacy Unspecified Animal",
            SpeciesId = speciesId,
            TrackingType = AnimalTrackingType.Unspecified,
            Quantity = 1,
            Sex = AnimalSex.Unknown,
            Status = AnimalStatus.Active,
            Revision = Guid.NewGuid()
        };

        db.Animals.Add(legacyAnimal);
        await db.SaveChangesAsync();

        var response = await client.PostAsJsonAsync(
            $"/animal/{legacyAnimal.Id}/acquisition",
            new
            {
                revision = legacyAnimal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content
            .ReadFromJsonAsync<CreateAnimalAcquisitionResponse>();

        Assert.NotNull(created);
        Assert.Equal(legacyAnimal.Id, created!.Id);
    }

    [Fact]
    public async Task GetAcquisition_Existing_Returns200()
    {
        var animal = await CreateAnimal(1, 1);

        await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Local breeder",
                    notes = "Born on farm"
                }
            });

        var response = await client.GetFromJsonAsync<GetAnimalAcquisitionResponse>(
            $"/animal/{animal.Id}/acquisition");

        Assert.NotNull(response);
        Assert.Equal(AnimalAcquisitionType.BornOnFarm, response!.Acquisition.AcquisitionType);
        Assert.Equal("Local breeder", response.Acquisition.Source);
    }

    [Fact]
    public async Task GetAcquisition_MissingAnimal_Returns404()
    {
        var response = await client.GetAsync(
            "/animal/00000000-0000-0000-0000-000000000001/acquisition");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GetAcquisition_NoAcquisition_Returns404()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.GetAsync(
            $"/animal/{animal.Id}/acquisition");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GetAcquisition_DeletedAnimal_ReturnsAcquisition()
    {
        var animal = await CreateAnimal(1, 1);

        await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Local breeder",
                    notes = "Born on farm"
                }
            });

        var current = await client.GetFromJsonAsync<GetAnimalResponse>(
            $"/animal/{animal.Id}");

        await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/deletion",
            new
            {
                revision = current!.Revision,
                reason = AnimalDeletionReason.TestData
            });

        var response = await client.GetFromJsonAsync<GetAnimalAcquisitionResponse>(
            $"/animal/{animal.Id}/acquisition");

        Assert.NotNull(response);
        Assert.Equal(AnimalAcquisitionType.BornOnFarm, response!.Acquisition.AcquisitionType);
    }

    [Fact]
    public async Task GetAnimal_IncludesAcquisition()
    {
        var animal = await CreateAnimal(1, 1);

        await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 2,
                    acquisitionDate = "2024-01-15",
                    source = "Auction",
                    notes = "Purchased"
                }
            });

        var got = await client.GetFromJsonAsync<GetAnimalResponse>(
            $"/animal/{animal.Id}");

        Assert.NotNull(got);
        Assert.NotNull(got!.Acquisition);
        Assert.Equal(AnimalAcquisitionType.Purchased, got.Acquisition.AcquisitionType);
    }

    [Fact]
    public async Task GetAnimal_NoAcquisition_ReturnsNull()
    {
        var animal = await CreateAnimal(1, 1);

        var got = await client.GetFromJsonAsync<GetAnimalResponse>(
            $"/animal/{animal.Id}");

        Assert.NotNull(got);
        Assert.Null(got!.Acquisition);
    }

    [Fact]
    public async Task CreateAcquisition_PostAnimalWithAcquisition_Succeeds()
    {
        var response = await client.PostAsJsonAsync("/animal", new
        {
            name = "Test Animal With Acquisition",
            speciesId,
            trackingType = 1,
            quantity = 1,
            sex = 0,
            acquisition = new
            {
                acquisitionType = 1,
                acquisitionDate = "2024-01-15",
                source = "Local breeder",
                notes = "Born on farm"
            }
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var added = (await response.Content
            .ReadFromJsonAsync<AddAnimalResponse>())!;

        Assert.NotNull(added.Acquisition);
        Assert.Equal(AnimalAcquisitionType.BornOnFarm, added.Acquisition.AcquisitionType);
        Assert.Equal("Local breeder", added.Acquisition.Source);
        Assert.Equal("Born on farm", added.Acquisition.Notes);
    }

    [Fact]
    public async Task CreateAcquisition_PostAnimalWithAcquisition_Atomicity()
    {
        var response = await client.PostAsJsonAsync("/animal", new
        {
            name = "Test Animal Atomic",
            speciesId,
            trackingType = 1,
            quantity = 1,
            sex = 0,
            acquisition = new
            {
                acquisitionType = 99, // Invalid type
                acquisitionDate = "2024-01-15",
                source = "Test",
                notes = "Test"
            }
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        // Verify no animal was created by checking list
        var animals = await client.GetFromJsonAsync<GetAnimalsResponse>("/animals");
        Assert.NotNull(animals);
        Assert.DoesNotContain(animals!.Items, a => a.Name == "Test Animal Atomic");
    }

    [Fact]
    public async Task CreateAcquisition_NoSideEffectsOnQuantity()
    {
        var animal = await CreateAnimal(2, 10);

        var beforeQuantity = animal.Quantity;

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var after = await client.GetFromJsonAsync<GetAnimalResponse>(
            $"/animal/{animal.Id}");

        Assert.Equal(beforeQuantity, after!.Quantity);
    }

    [Fact]
    public async Task CreateAcquisition_NoSideEffectsOnTrackingType()
    {
        var animal = await CreateAnimal(1, 1);

        var beforeTrackingType = animal.TrackingType;

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var after = await client.GetFromJsonAsync<GetAnimalResponse>(
            $"/animal/{animal.Id}");

        Assert.Equal(beforeTrackingType, after!.TrackingType);
    }

    [Fact]
    public async Task CreateAcquisition_NoSideEffectsOnStatus()
    {
        var animal = await CreateAnimal(1, 1);

        var beforeStatus = animal.Status;

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "Test"
                }
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var after = await client.GetFromJsonAsync<GetAnimalResponse>(
            $"/animal/{animal.Id}");

        Assert.Equal(beforeStatus, after!.Status);
    }

    [Fact]
    public async Task CreateAcquisition_NoAnimalHistoryEntry()
    {
        var animal = await CreateAnimal(1, 1);

        var historyBefore = await client.GetFromJsonAsync<AnimalHistoryResponse>(
            $"/animal/{animal.Id}/history");

        await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "Test"
                }
            });

        var historyAfter = await client.GetFromJsonAsync<AnimalHistoryResponse>(
            $"/animal/{animal.Id}/history");

        Assert.Equal(historyBefore!.TotalCount, historyAfter!.TotalCount);
    }

    [Fact]
    public async Task CreateAcquisition_OrdinaryAnimalCreation_WithoutAcquisition_Succeeds()
    {
        var response = await client.PostAsJsonAsync("/animal", new
        {
            name = "Test Animal No Acquisition",
            speciesId,
            trackingType = 1,
            quantity = 1,
            sex = 0
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var added = (await response.Content
            .ReadFromJsonAsync<AddAnimalResponse>())!;

        var got = await client.GetFromJsonAsync<GetAnimalResponse>(
            $"/animal/{added.Id}");

        Assert.NotNull(got);
        Assert.Null(got!.Acquisition);
    }

    [Fact]
    public async Task DatabaseConstraint_AcquisitionTypeAllowed_RejectedAtDatabaseLevel()
    {
        var animal = await CreateAnimal(1, 1);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider
            .GetRequiredService<FarmStatsDbContext>();

        var badAcquisition = new AnimalAcquisition
        {
            Id = Guid.NewGuid(),
            AnimalId = animal.Id,
            AcquisitionType = (AnimalAcquisitionType)99,
            AcquisitionDate = new DateOnly(2024, 1, 15),
            RecordedAtUtc = DateTimeOffset.UtcNow
        };

        db.AnimalAcquisitions.Add(badAcquisition);

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task DatabaseConstraint_UniqueAnimalId_RejectedAtDatabaseLevel()
    {
        var animal = await CreateAnimal(1, 1);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider
            .GetRequiredService<FarmStatsDbContext>();

        var firstAcquisition = new AnimalAcquisition
        {
            Id = Guid.NewGuid(),
            AnimalId = animal.Id,
            AcquisitionType = AnimalAcquisitionType.BornOnFarm,
            AcquisitionDate = new DateOnly(2024, 1, 15),
            RecordedAtUtc = DateTimeOffset.UtcNow
        };

        db.AnimalAcquisitions.Add(firstAcquisition);
        await db.SaveChangesAsync();

        var secondAcquisition = new AnimalAcquisition
        {
            Id = Guid.NewGuid(),
            AnimalId = animal.Id,
            AcquisitionType = AnimalAcquisitionType.Purchased,
            AcquisitionDate = new DateOnly(2024, 1, 16),
            RecordedAtUtc = DateTimeOffset.UtcNow
        };

        db.AnimalAcquisitions.Add(secondAcquisition);

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task AppendOnlyGuard_UpdateViaTrackedEntity_Throws()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "Test"
                }
            });

        var created = await response.Content
            .ReadFromJsonAsync<CreateAnimalAcquisitionResponse>();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider
            .GetRequiredService<FarmStatsDbContext>();

        var acquisition = await db.AnimalAcquisitions
            .FirstAsync(a => a.Id == created!.AcquisitionId);

        acquisition.Source = "Modified";

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.SaveChangesAsync());

        Assert.Contains("append-only", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AppendOnlyGuard_DeleteViaTrackedEntity_Throws()
    {
        var animal = await CreateAnimal(1, 1);

        var response = await client.PostAsJsonAsync(
            $"/animal/{animal.Id}/acquisition",
            new
            {
                revision = animal.Revision,
                acquisition = new
                {
                    acquisitionType = 1,
                    acquisitionDate = "2024-01-15",
                    source = "Test",
                    notes = "Test"
                }
            });

        var created = await response.Content
            .ReadFromJsonAsync<CreateAnimalAcquisitionResponse>();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider
            .GetRequiredService<FarmStatsDbContext>();

        var acquisition = await db.AnimalAcquisitions
            .FirstAsync(a => a.Id == created!.AcquisitionId);

        db.AnimalAcquisitions.Remove(acquisition);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.SaveChangesAsync());

        Assert.Contains("append-only", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateAcquisition_ConcurrentWithNote_Returns409ForOne()
    {
        var animal = await CreateAnimal(1, 1);

        await using var race = new CoordinatedRace(barrier, TimeSpan.FromSeconds(30));

        var responses = await race.RunWithBarrierAsync(2,
            ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/acquisition",
                new
                {
                    revision = animal.Revision,
                    acquisition = new
                    {
                        acquisitionType = 1,
                        acquisitionDate = "2024-01-15",
                        source = "Test",
                        notes = "Test"
                    }
                }, ct),
            ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/notes",
                new
                {
                    revision = animal.Revision,
                    text = "Note racing acquisition",
                    effectiveDate = "2024-01-15"
                }, ct));

        Assert.Equal(2, race.Arrivals);
        Assert.Equal(2, race.ParticipantContexts.Distinct().Count());

        var acqConflict = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Conflict &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/acquisition") == true);

        var noteConflict = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Conflict &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/notes") == true);

        var acqOk = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Created &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/acquisition") == true);

        var noteOk = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Created &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/notes") == true);

        Assert.Equal(1, acqConflict + noteConflict);
        Assert.Equal(1, acqOk + noteOk);

        if (acqOk == 1)
        {
            var list = await client.GetFromJsonAsync<GetAnimalAcquisitionResponse>(
                $"/animal/{animal.Id}/acquisition");
            Assert.NotNull(list);
        }
        else
        {
            var list = await client.GetAsync($"/animal/{animal.Id}/acquisition");
            Assert.Equal(HttpStatusCode.NotFound, list.StatusCode);
        }
    }

    [Fact]
    public async Task CreateAcquisition_ConcurrentWithNote_Atomicity_NoPartialEffects()
    {
        var animal = await CreateAnimal(1, 1);

        await using var race = new CoordinatedRace(barrier, TimeSpan.FromSeconds(30));

        await race.RunWithBarrierAsync(2,
            ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/acquisition",
                new
                {
                    revision = animal.Revision,
                    acquisition = new
                    {
                        acquisitionType = 1,
                        acquisitionDate = "2024-01-15",
                        source = "Test",
                        notes = "Test"
                    }
                }, ct),
            ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/notes",
                new
                {
                    revision = animal.Revision,
                    text = "Note racing acquisition",
                    effectiveDate = "2024-01-15"
                }, ct));

        Assert.Equal(2, race.ParticipantContexts.Distinct().Count());

        var acqResponse = await client.GetAsync($"/animal/{animal.Id}/acquisition");
        var noteList = await client.GetFromJsonAsync<GetAnimalNotesResponse>(
            $"/animal/{animal.Id}/notes");

        Assert.NotNull(noteList);

        bool acqExists = acqResponse.StatusCode == HttpStatusCode.OK;
        int noteCount = noteList.Items.Count;

        Assert.True(acqExists == false || acqExists == true);
        Assert.True(noteCount == 0 || noteCount == 1);

        int total = (acqExists ? 1 : 0) + noteCount;
        Assert.Equal(1, total);
    }

    [Fact]
    public async Task CreateAcquisition_ConcurrentWithWeight_Returns409ForOne()
    {
        var animal = await CreateAnimal(1, 1);

        await using var race = new CoordinatedRace(barrier, TimeSpan.FromSeconds(30));

        var responses = await race.RunWithBarrierAsync(2,
            ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/acquisition",
                new
                {
                    revision = animal.Revision,
                    acquisition = new
                    {
                        acquisitionType = 1,
                        acquisitionDate = "2024-01-15",
                        source = "Test",
                        notes = "Test"
                    }
                }, ct),
            ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/weight-measurements",
                new
                {
                    revision = animal.Revision,
                    value = 150.0m,
                    unit = 0,
                    measurementDate = "2024-01-15"
                }, ct));

        Assert.Equal(2, race.Arrivals);
        Assert.Equal(2, race.ParticipantContexts.Distinct().Count());

        var acqConflict = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Conflict &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/acquisition") == true);

        var weightConflict = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Conflict &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/weight-measurements") == true);

        var acqOk = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Created &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/acquisition") == true);

        var weightOk = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Created &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/weight-measurements") == true);

        Assert.Equal(1, acqConflict + weightConflict);
        Assert.Equal(1, acqOk + weightOk);
    }

    [Fact]
    public async Task CreateAcquisition_ConcurrentWithUpdateAnimal_Returns409ForOne()
    {
        var animal = await CreateAnimal(1, 1);

        await using var race = new CoordinatedRace(barrier, TimeSpan.FromSeconds(30));

        var responses = await race.RunWithBarrierAsync(2,
            ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/acquisition",
                new
                {
                    revision = animal.Revision,
                    acquisition = new
                    {
                        acquisitionType = 1,
                        acquisitionDate = "2024-01-15",
                        source = "Test",
                        notes = "Test"
                    }
                }, ct),
            ct => client.PutAsJsonAsync(
                $"/animal/{animal.Id}",
                new
                {
                    revision = animal.Revision,
                    name = "Updated Name",
                    speciesId = animal.SpeciesId,
                    trackingType = animal.TrackingType,
                    quantity = animal.Quantity,
                    sex = animal.Sex,
                    color = animal.Color,
                    birthdate = animal.Birthdate,
                    areaId = animal.AreaId
                }, ct));

        Assert.Equal(2, race.Arrivals);
        Assert.Equal(2, race.ParticipantContexts.Distinct().Count());

        var acqConflict = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Conflict &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/acquisition") == true);

        var updateConflict = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Conflict &&
            r.RequestMessage?.RequestUri?.AbsolutePath.EndsWith($"/animal/{animal.Id}") == true);

        var acqOk = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Created &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/acquisition") == true);

        var updateOk = responses.Count(r =>
            r.StatusCode == HttpStatusCode.OK &&
            r.RequestMessage?.RequestUri?.AbsolutePath.EndsWith($"/animal/{animal.Id}") == true);

        Assert.Equal(1, acqConflict + updateConflict);
        Assert.Equal(1, acqOk + updateOk);
    }

    [Fact]
    public async Task CreateAcquisition_ConcurrentWithDeletion_Returns409ForOne()
    {
        var animal = await CreateAnimal(1, 1);

        await using var race = new CoordinatedRace(barrier, TimeSpan.FromSeconds(30));

        var responses = await race.RunWithBarrierAsync(2,
            ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/acquisition",
                new
                {
                    revision = animal.Revision,
                    acquisition = new
                    {
                        acquisitionType = 1,
                        acquisitionDate = "2024-01-15",
                        source = "Test",
                        notes = "Test"
                    }
                }, ct),
            ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/deletion",
                new
                {
                    revision = animal.Revision,
                    reason = AnimalDeletionReason.TestData
                }, ct));

        Assert.Equal(2, race.Arrivals);
        Assert.Equal(2, race.ParticipantContexts.Distinct().Count());

        var acqConflict = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Conflict &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/acquisition") == true);

        var deletionConflict = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Conflict &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/deletion") == true);

        var acqOk = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Created &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/acquisition") == true);

        var deletionOk = responses.Count(r =>
            r.StatusCode == HttpStatusCode.OK &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/deletion") == true);

        Assert.Equal(1, acqConflict + deletionConflict);
        Assert.Equal(1, acqOk + deletionOk);

        if (acqOk == 1)
        {
            var list = await client.GetFromJsonAsync<GetAnimalAcquisitionResponse>(
                $"/animal/{animal.Id}/acquisition");
            Assert.NotNull(list);
        }
        else
        {
            var list = await client.GetAsync($"/animal/{animal.Id}/acquisition");
            Assert.Equal(HttpStatusCode.NotFound, list.StatusCode);
        }
    }

    [Fact]
    public async Task CreateAcquisition_ConcurrentWithQuantityEvent_Returns409ForOne()
    {
        var animal = await CreateAnimal(2, 10);

        await using var race = new CoordinatedRace(barrier, TimeSpan.FromSeconds(30));

        var responses = await race.RunWithBarrierAsync(2,
            ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/acquisition",
                new
                {
                    revision = animal.Revision,
                    acquisition = new
                    {
                        acquisitionType = 1,
                        acquisitionDate = "2024-01-15",
                        source = "Test",
                        notes = "Test"
                    }
                }, ct),
            ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/quantity-events",
                new
                {
                    revision = animal.Revision,
                    eventType = 0, // Addition
                    quantity = 5,
                    effectiveDate = "2024-01-15"
                }, ct));

        Assert.Equal(2, race.Arrivals);
        Assert.Equal(2, race.ParticipantContexts.Distinct().Count());

        var acqConflict = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Conflict &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/acquisition") == true);

        var qtyConflict = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Conflict &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/quantity-events") == true);

        var acqOk = responses.Count(r =>
            r.StatusCode == HttpStatusCode.Created &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/acquisition") == true);

        var qtyOk = responses.Count(r =>
            r.StatusCode == HttpStatusCode.OK &&
            r.RequestMessage?.RequestUri?.AbsolutePath.Contains("/quantity-events") == true);

        Assert.Equal(1, acqConflict + qtyConflict);
        Assert.Equal(1, acqOk + qtyOk);
    }

    [Fact]
    public async Task SaveBarrier_CleanupWhenParticipantNeverArrives()
    {
        // Arrange: create an animal and arm barrier for 2 participants
        var animal = await CreateAnimal(1, 1);
        var originalRevision = animal.Revision;

        // Use CoordinatedRace helper with a deadline in an explicit scope
        await using (var race = new CoordinatedRace(barrier, TimeSpan.FromSeconds(30)))
        {
            race.Arm(2);

            // Act: Fire ONE request through the helper (second participant never arrives)
            race.StartRequest(ct => client.PostAsJsonAsync(
                $"/animal/{animal.Id}/acquisition",
                new
                {
                    revision = animal.Revision,
                    acquisition = new
                    {
                        acquisitionType = 1,
                        acquisitionDate = "2024-01-15",
                        source = "Test",
                        notes = "Test"
                    }
                }, ct));

            // Wait for first participant to arrive at barrier (deterministic, not sleep)
            await race.WaitForFirstArrivalAsync(TimeSpan.FromSeconds(10));

            // Assert: First participant arrived but is waiting for second
            Assert.Equal(1, race.Arrivals);
            Assert.Single(race.ParticipantContexts);

            // Cleanup: Cancel the race (simulates test abort/failure)
            race.Cancel();

            // Await the request outcome (will fail due to cancellation propagation)
            HttpResponseMessage[] responses;
            try
            {
                responses = await race.WaitForResponsesAsync();
            }
            catch (TaskCanceledException)
            {
                // Request was cancelled - this is expected
                responses = Array.Empty<HttpResponseMessage>();
            }
            catch (AggregateException ae) when (ae.InnerExceptions.All(e => e is TaskCanceledException))
            {
                responses = Array.Empty<HttpResponseMessage>();
            }

            // Verify response indicates failure (not Created/Conflict)
            foreach (var response in responses)
            {
                Assert.False(response.IsSuccessStatusCode);
                Assert.NotEqual(HttpStatusCode.Conflict, response.StatusCode);
            }
        } // race.DisposeAsync() called here: cancels CTS + barrier, awaits tasks, disposes race CTS

        // The request should have failed - cancellation propagated to server
        // (responses observed inside the scope above)

        // Verify no acquisition was persisted (query AnimalAcquisitions directly via fresh DbContext)
        using var scope = factory.Services.CreateScope();
        var freshDb = scope.ServiceProvider.GetRequiredService<FarmStatsDbContext>();
        var acquisitionExists = await freshDb.AnimalAcquisitions
            .AnyAsync(a => a.AnimalId == animal.Id);
        Assert.False(acquisitionExists, "No acquisition should be persisted after abort");

        // Verify animal revision is unchanged
        var animalAfter = await freshDb.Animals
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(a => a.Id == animal.Id);
        Assert.NotNull(animalAfter);
        Assert.Equal(originalRevision, animalAfter!.Revision);

        // Also verify GET returns 404 (redundant but explicit)
        var getResponse = await client.GetAsync($"/animal/{animal.Id}/acquisition");
        Assert.Equal(HttpStatusCode.NotFound, getResponse.StatusCode);
    }

    private sealed class SaveBarrier : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private TaskCompletionSource release = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource firstArrival = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        private int armed;
        private int arrivals;
        private CancellationTokenSource barrierCts = new();
        private readonly List<Task> participantTasks = new();

        public int Arrivals => System.Threading.Volatile.Read(ref arrivals);
        public System.Collections.Concurrent.ConcurrentBag<Guid> Contexts { get; } = new();
        public int ExpectedParticipants { get; private set; } = 2;

        public Task FirstArrivalSignal => firstArrival.Task;

        public void Arm(int expectedParticipants = 2)
        {
            ExpectedParticipants = expectedParticipants;
            System.Threading.Volatile.Write(ref armed, 1);
            System.Threading.Interlocked.Exchange(ref arrivals, 0);
            Contexts.Clear();
            release.TrySetResult(); // reset in case of reuse
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            firstArrival = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            barrierCts.Cancel();
            barrierCts.Dispose();
            barrierCts = new CancellationTokenSource();
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var token = System.Threading.Volatile.Read(ref armed) == 1
                ? barrierCts.Token
                : cancellationToken;

            if (System.Threading.Volatile.Read(ref armed) == 1)
            {
                var contextId = eventData.Context!.ContextId.InstanceId;
                Contexts.Add(contextId);

                var arrivalNum = System.Threading.Interlocked.Increment(ref arrivals);
                if (arrivalNum == 1)
                {
                    firstArrival.TrySetResult();
                }
                if (arrivalNum == ExpectedParticipants)
                {
                    release.TrySetResult();
                }

                try
                {
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                }
                catch (OperationCanceledException)
                {
                    // Barrier cancelled (test abort) - propagate cancellation, do NOT proceed to persistence
                    throw;
                }
            }

            return result;
        }

        public void Cancel()
        {
            try
            {
                barrierCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed - ignore
            }
            release.TrySetCanceled();
            firstArrival.TrySetCanceled();
        }

        public async Task DisposeAsync()
        {
            Cancel();
            // Wait for any remaining participants with a short timeout
            try
            {
                await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch { }
            try
            {
                barrierCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed - ignore
            }
        }

        public IReadOnlyList<Guid> ParticipantContexts => Contexts.ToList();
    }
}
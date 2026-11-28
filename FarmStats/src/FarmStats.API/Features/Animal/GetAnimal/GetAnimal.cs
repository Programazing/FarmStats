using FarmStats.API.Data.Entities;
using FarmStats.API.Data;
using FarmStats.API.Features.Animal.Lifecycle;
using FarmStats.API.Features.Animal.AddAnimalAcquisition;
using Microsoft.EntityFrameworkCore;

namespace FarmStats.API.Features.Animal.GetAnimal;

public sealed class Endpoint(FarmStatsDbContext db)
    : Endpoint<GetAnimalRequest, GetAnimalResponse>
{
    public override void Configure()
    {
        Get("/animal/{Id}");
        Description(builder => builder.WithTags("Animal"));

        // Local development only.
        // Replace with your authorization policy when authentication is added.
        AllowAnonymous();

        Summary(summary =>
        {
            summary.Summary = "Get an animal by ID";

            summary.Description =
                "Returns the details of a single animal, including the latest weight measurement if any and acquisition information if recorded.";

            summary.Response<GetAnimalResponse>(
                StatusCodes.Status200OK,
                "The animal was found.");

            summary.Response(
                StatusCodes.Status404NotFound,
                "The animal does not exist.");
        });
    }

    public override async Task HandleAsync(
        GetAnimalRequest req,
        CancellationToken ct)
    {
        var animal = await db.Animals
            .AsNoTracking()
            .Where(a => a.Id == req.Id)
            .Select(a => new GetAnimalResponse
            {
                Revision = a.Revision,
                Id = a.Id,
                Name = a.Name,
                SpeciesId = a.SpeciesId,
                BreedId = a.BreedId,
                TrackingType = a.TrackingType,
                Quantity = a.Quantity,
                ReferenceId = a.ReferenceId,
                Sex = (int)a.Sex,
                Color = a.Color,
                Birthdate = a.Birthdate,
                AreaId = a.AreaId,
                Status = a.Status,
                StatusEffectiveDate = a.StatusEffectiveDate,
                StatusNotes = a.StatusNotes,
                LatestWeight = db.AnimalWeightMeasurements
                    .Where(m => m.AnimalId == a.Id)
                    .OrderByDescending(m => m.MeasurementDate)
                    .ThenByDescending(m => m.RecordedAtUtc)
                    .ThenBy(m => m.Id)
                    .Select(m => new LatestWeightSummary
                    {
                        MeasurementId = m.Id,
                        Value = m.Value,
                        Unit = m.Unit,
                        MeasurementDate = m.MeasurementDate,
                        RecordedAtUtc = m.RecordedAtUtc
                    })
                    .FirstOrDefault(),
                Acquisition = db.AnimalAcquisitions
                    .Where(aq => aq.AnimalId == a.Id)
                    .Select(aq => new AnimalAcquisitionSummary
                    {
                        Id = aq.Id,
                        AcquisitionType = aq.AcquisitionType,
                        AcquisitionDate = aq.AcquisitionDate,
                        Source = aq.Source,
                        Notes = aq.Notes,
                        RecordedAtUtc = aq.RecordedAtUtc
                    })
                    .FirstOrDefault()
            })
            .SingleOrDefaultAsync(ct);

        if (animal is null)
        {
            await Send.NotFoundAsync();
            return;
        }

        await Send.OkAsync(animal);
    }
}

public sealed class GetAnimalRequest
{
    public Guid Id { get; set; }
}

public sealed class GetAnimalResponse
{
    public Guid Revision { get; init; }

    public Guid Id { get; init; }

    public string Name { get; init; } = string.Empty;

    public Guid SpeciesId { get; init; }

    public Guid? BreedId { get; init; }

    public AnimalTrackingType TrackingType { get; init; }

    public int Quantity { get; init; }

    public string? ReferenceId { get; init; }

    public int Sex { get; init; }

    public string? Color { get; init; }

    public DateOnly? Birthdate { get; init; }

    public Guid? AreaId { get; init; }

    public AnimalStatus Status { get; init; }

    public DateOnly? StatusEffectiveDate { get; init; }

    public string? StatusNotes { get; init; }

    public LatestWeightSummary? LatestWeight { get; init; }

    public AnimalAcquisitionSummary? Acquisition { get; init; }
}

public sealed class Validator : Validator<GetAnimalRequest>
{
    public Validator()
    {
        RuleFor(x => x.Id)
            .NotEmpty()
            .WithMessage("Animal ID must not be an empty GUID.");
    }
}

using FarmStats.API.Data;
using FarmStats.API.Data.Entities;
using FarmStats.API.Features.Animal.Lifecycle;
using Microsoft.EntityFrameworkCore;

namespace FarmStats.API.Features.Animal.GetAnimalAcquisition;

public sealed class Endpoint(FarmStatsDbContext db) : Endpoint<GetAnimalAcquisitionRequest, GetAnimalAcquisitionResponse>
{
    public override void Configure()
    {
        Get("/animal/{Id}/acquisition");
        Description(builder => builder.WithTags("Animal"));
        AllowAnonymous(); // Development only.

        Summary(summary =>
        {
            summary.Summary = "Get acquisition information for an animal";
            summary.Description =
                "Returns the acquisition for the specified animal, including for soft-deleted records. " +
                "Returns 404 if animal not found or has no acquisition record.";
            summary.Response<GetAnimalAcquisitionResponse>(200, "The acquisition record.");
            summary.Response(404, "Animal not found or no acquisition recorded.");
        });
    }

    public override async Task HandleAsync(GetAnimalAcquisitionRequest req, CancellationToken ct)
    {
        var revision = await db.Animals.IgnoreQueryFilters()
            .Where(a => a.Id == req.Id)
            .Select(a => (Guid?)a.Revision)
            .FirstOrDefaultAsync(ct);

        if (revision is null)
        {
            await Send.NotFoundAsync();
            return;
        }

        var acquisition = await db.AnimalAcquisitions
            .Where(a => a.AnimalId == req.Id)
            .Select(a => new AnimalAcquisitionSummary
            {
                Id = a.Id,
                AcquisitionType = a.AcquisitionType,
                AcquisitionDate = a.AcquisitionDate,
                Source = a.Source,
                Notes = a.Notes,
                RecordedAtUtc = a.RecordedAtUtc
            })
            .FirstOrDefaultAsync(ct);

        if (acquisition is null)
        {
            await Send.NotFoundAsync();
            return;
        }

        await Send.OkAsync(new GetAnimalAcquisitionResponse
        {
            Revision = revision.Value,
            Acquisition = acquisition
        });
    }
}

public sealed class GetAnimalAcquisitionRequest
{
    [RouteParam]
    public Guid Id { get; set; }
}

public sealed class GetAnimalAcquisitionResponse
{
    public Guid Revision { get; init; }

    public AnimalAcquisitionSummary Acquisition { get; init; } = null!;
}

public sealed class Validator : Validator<GetAnimalAcquisitionRequest>
{
    public Validator()
    {
        RuleFor(req => req.Id)
            .NotEmpty()
            .WithMessage("Animal ID must not be an empty GUID.");
    }
}
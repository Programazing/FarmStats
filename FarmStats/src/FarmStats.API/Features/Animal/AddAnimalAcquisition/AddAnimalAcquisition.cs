using FarmStats.API.Data;
using FarmStats.API.Data.Entities;
using FarmStats.API.Features.Animal.Lifecycle;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FarmStats.API.Features.Animal.AddAnimalAcquisition;

public sealed class Endpoint(FarmStatsDbContext db) : Endpoint<CreateAnimalAcquisitionRequest, CreateAnimalAcquisitionResponse>
{
    public override void Configure()
    {
        Post("/animal/{Id}/acquisition");
        Description(builder => builder.WithTags("Animal"));
        AllowAnonymous(); // Development only.

        Summary(summary =>
        {
            summary.Summary = "Add acquisition information to an animal";
            summary.Description =
                "Supply the animal's current revision; stale revisions return 409. " +
                "Acquisition attaches to active or inactive animals. Deleted animals return 404. " +
                "AcquisitionType is required. Date optional; cannot be in the future (UTC). " +
                "Source and Notes are optional; trimmed and limited to 2000 characters. " +
                "Unknown type (0) requires at least one of date, source, or notes. " +
                "Returns the created acquisition and the animal's new revision.";
            summary.Response<CreateAnimalAcquisitionResponse>(201, "The created acquisition and updated animal revision.");
            summary.Response(400, "Invalid acquisition type, date, source, notes, or revision.");
            summary.Response(404, "Animal not found or deleted.");
            summary.Response(409, "Concurrent modification or acquisition already exists; reload and retry.");
        });
    }

    public override async Task HandleAsync(CreateAnimalAcquisitionRequest req, CancellationToken ct)
    {
        var animal = await db.Animals
            .SingleOrDefaultAsync(a => a.Id == req.Id, ct);

        if (animal is null)
        {
            await Send.NotFoundAsync();
            return;
        }

        if (animal.Revision != req.Revision)
        {
            await AnimalLifecycleSupport.WriteConcurrencyProblem(HttpContext);
            return;
        }

        if (animal.DeletedAtUtc is not null)
        {
            await Send.NotFoundAsync();
            return;
        }

        // Check if acquisition already exists
        var existingAcquisition = await db.AnimalAcquisitions
            .AnyAsync(a => a.AnimalId == animal.Id, ct);

        if (existingAcquisition)
        {
            await Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Acquisition already exists",
                detail: "This animal already has an acquisition record.")
            .ExecuteAsync(HttpContext);
            return;
        }

        // Validate acquisition object
        var acquisitionRequest = req.Acquisition;
        if (acquisitionRequest is null)
        {
            AddError("Acquisition object is required");
            ThrowIfAnyErrors();
            return;
        }

        // Validate AcquisitionType is explicitly supplied
        if (acquisitionRequest.AcquisitionType is null)
        {
            AddError(r => r.Acquisition!.AcquisitionType, "AcquisitionType is required when acquisition object is supplied.");
        }
        else if (!Enum.IsDefined(typeof(AnimalAcquisitionType), acquisitionRequest.AcquisitionType.Value))
        {
            AddError(r => r.Acquisition!.AcquisitionType, "AcquisitionType must be a valid value (0 = Unknown, 1 = BornOnFarm, 2 = Purchased, 3 = Gifted, 4 = TransferredIn).");
        }

        var maxDate = DateOnly.FromDateTime(DateTime.UtcNow);
        if (acquisitionRequest.AcquisitionDate.HasValue && acquisitionRequest.AcquisitionDate.Value > maxDate)
        {
            AddError(r => r.Acquisition!.AcquisitionDate, "Acquisition date cannot be in the future (UTC).");
        }

        var cleanedSource = AnimalLifecycleSupport.Clean(acquisitionRequest.Source);
        if (acquisitionRequest.Source is not null && string.IsNullOrEmpty(cleanedSource))
        {
            AddError(r => r.Acquisition!.Source, "Source cannot be empty or whitespace only.");
        }
        else if (cleanedSource is not null && cleanedSource.Length > 2000)
        {
            AddError(r => r.Acquisition!.Source, "Source cannot exceed 2000 characters after trimming.");
        }

        var cleanedNotes = AnimalLifecycleSupport.Clean(acquisitionRequest.Notes);
        if (acquisitionRequest.Notes is not null && string.IsNullOrEmpty(cleanedNotes))
        {
            AddError(r => r.Acquisition!.Notes, "Notes cannot be empty or whitespace only.");
        }
        else if (cleanedNotes is not null && cleanedNotes.Length > 2000)
        {
            AddError(r => r.Acquisition!.Notes, "Notes cannot exceed 2000 characters after trimming.");
        }

        // Reject empty Unknown acquisition
        if (acquisitionRequest.AcquisitionType == AnimalAcquisitionType.Unknown
            && acquisitionRequest.AcquisitionDate is null
            && cleanedSource is null
            && cleanedNotes is null)
        {
            AddError("At least one acquisition detail is required");
        }

        ThrowIfAnyErrors();

        var acquisition = new AnimalAcquisition
        {
            AnimalId = animal.Id,
            AcquisitionType = acquisitionRequest.AcquisitionType!.Value,
            AcquisitionDate = acquisitionRequest.AcquisitionDate,
            Source = cleanedSource,
            Notes = cleanedNotes,
            RecordedAtUtc = DateTimeOffset.UtcNow
        };

        db.Entry(animal).Property(a => a.Revision).OriginalValue = req.Revision;
        db.Entry(animal).Property(a => a.Revision).IsModified = true;

        db.AnimalAcquisitions.Add(acquisition);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await AnimalLifecycleSupport.WriteConcurrencyProblem(HttpContext);
            return;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pgEx
            && pgEx.SqlState == "23505"
            && pgEx.ConstraintName == "IX_AnimalAcquisitions_AnimalId")
        {
            await Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Acquisition already exists",
                detail: "This animal already has an acquisition record.")
            .ExecuteAsync(HttpContext);
            return;
        }

        await Send.ResponseAsync(new CreateAnimalAcquisitionResponse
        {
            Id = animal.Id,
            Revision = animal.Revision,
            AcquisitionId = acquisition.Id,
            AcquisitionType = acquisition.AcquisitionType,
            AcquisitionDate = acquisition.AcquisitionDate,
            Source = acquisition.Source,
            Notes = acquisition.Notes,
            RecordedAtUtc = acquisition.RecordedAtUtc
        }, 201, ct);
    }
}

public sealed class CreateAnimalAcquisitionRequest
{
    public Guid Revision { get; set; }

    [RouteParam]
    public Guid Id { get; set; }

    public CreateAcquisitionRequest? Acquisition { get; set; }
}

public sealed class CreateAnimalAcquisitionValidator : Validator<CreateAnimalAcquisitionRequest>
{
    public CreateAnimalAcquisitionValidator()
    {
        RuleFor(req => req.Revision)
            .NotEmpty()
            .WithMessage("A non-empty revision is required.");

        RuleFor(req => req.Id)
            .NotEmpty()
            .WithMessage("Animal ID must not be an empty GUID.");

        RuleFor(req => req.Acquisition)
            .NotNull()
            .WithMessage("Acquisition object is required.");
    }
}
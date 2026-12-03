using BasketElo.Api.Auth;
using BasketElo.Domain.Admin;
using BasketElo.Domain.Competitions;
using BasketElo.Domain.Elo;
using BasketElo.Domain.Entities;
using BasketElo.Infrastructure.Identity;
using BasketElo.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;

namespace BasketElo.Api.Controllers;

[ApiController]
[Route("api/admin/competitions")]
[RequireInternalAdmin]
public class AdminCompetitionsController(BasketEloDbContext dbContext) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<CompetitionAdminListResponse>> GetCompetitions(
        [FromQuery] string? search,
        [FromQuery] string? supportPolicy,
        [FromQuery] string? countryCode,
        [FromQuery] bool? active,
        [FromQuery] bool gameGap = false,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 10, 200);
        var query = dbContext.Competitions.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(supportPolicy))
        {
            var normalizedPolicy = NormalizePolicy(supportPolicy);
            if (normalizedPolicy is null) return BadRequest("Unknown support policy.");
            query = query.Where(x => x.SupportPolicy == normalizedPolicy);
        }

        if (active.HasValue)
        {
            query = query.Where(x => x.IsActive == active.Value);
        }

        var normalizedCountry = CountryCodeCatalog.Normalize(countryCode);
        if (!string.IsNullOrWhiteSpace(normalizedCountry))
        {
            query = normalizedCountry == "UNK"
                ? query.Where(x => x.CountryCode == null || x.CountryCode == "" || x.CountryCode == "UNK")
                : query.Where(x => x.CountryCode == normalizedCountry);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(x =>
                EF.Functions.ILike(x.Name, $"%{term}%") ||
                EF.Functions.ILike(x.Type, $"%{term}%") ||
                x.Aliases.Any(alias => EF.Functions.ILike(alias.AliasName, $"%{term}%")) ||
                x.Aliases.Any(alias => EF.Functions.ILike(alias.SourceCompetitionId, $"%{term}%")));
        }

        if (gameGap)
        {
            var nowUtc = DateTime.UtcNow;
            var monitored = await query
                .Where(x => x.IsActive && x.MonitorGameGaps && x.SupportPolicy == CompetitionSupportPolicies.Supported)
                .Select(x => new
                {
                    x.Id,
                    x.CreatedAtUtc,
                    LastGameUtc = dbContext.Games
                        .Where(game => game.CompetitionId == x.Id && game.GameDateTimeUtc <= nowUtc)
                        .Max(game => (DateTime?)game.GameDateTimeUtc)
                })
                .ToListAsync(cancellationToken);
            var overdueIds = monitored
                .Where(x => CompetitionGameGapPolicy.ShouldAlert(x.LastGameUtc ?? x.CreatedAtUtc, nowUtc))
                .Select(x => x.Id)
                .ToArray();
            query = query.Where(x => overdueIds.Contains(x.Id));
        }

        var totalCount = await query.CountAsync(cancellationToken);
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        page = Math.Min(page, totalPages);
        var rows = await query
            .OrderBy(x => x.Name)
            .ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new
            {
                x.Id,
                x.Name,
                x.Type,
                x.CountryCode,
                x.EloPoolKey,
                x.Tier,
                x.IsActive,
                x.MonitorGameGaps,
                x.SupportPolicy,
                x.HomeAdvantagePolicy,
                AliasCount = dbContext.CompetitionAliases.Count(alias => alias.CompetitionId == x.Id),
                GameCount = dbContext.Games.Count(game => game.CompetitionId == x.Id),
                OpenReviewCount = dbContext.CurrentResultReviews.Count(review =>
                    review.Status == "open" && review.SuggestedCompetitionName == x.Name)
            })
            .ToListAsync(cancellationToken);

        return Ok(new CompetitionAdminListResponse(
            rows.Select(x => new CompetitionAdminListItem(
                x.Id, x.Name, x.Type, x.CountryCode, x.EloPoolKey, x.Tier, x.IsActive, x.MonitorGameGaps,
                x.SupportPolicy, x.HomeAdvantagePolicy, x.AliasCount, x.GameCount, x.OpenReviewCount)).ToList(),
            page, pageSize, totalCount, totalPages));
    }

    [HttpGet("countries")]
    public async Task<ActionResult<IReadOnlyList<CompetitionCountryOption>>> GetCountryOptions(
        CancellationToken cancellationToken)
    {
        var countryCodes = await dbContext.Competitions
            .AsNoTracking()
            .Select(x => x.CountryCode)
            .ToListAsync(cancellationToken);

        var countries = countryCodes
            .GroupBy(x => CountryCodeCatalog.Normalize(x) ?? "UNK", StringComparer.OrdinalIgnoreCase)
            .Select(group => new CompetitionCountryOption(
                group.Key,
                CountryCodeCatalog.DisplayName(group.Key) is { Length: > 0 } name
                    ? name
                    : group.Key switch
                    {
                        "UNK" => "Unknown / unset",
                        "INT" => "International",
                        _ => group.Key
                    },
                group.Count()))
            .OrderBy(x => x.Name)
            .ToList();

        return Ok(countries);
    }

    [HttpGet("options")]
    public async Task<ActionResult<IReadOnlyList<CompetitionAdminOption>>> GetOptions(
        CancellationToken cancellationToken)
    {
        var options = await dbContext.Competitions
            .AsNoTracking()
            .Where(x => x.IsActive)
            .OrderBy(x => x.Name)
            .Select(x => new CompetitionAdminOption(x.Id, x.Name, x.CountryCode, x.SupportPolicy, x.HomeAdvantagePolicy))
            .ToListAsync(cancellationToken);
        return Ok(options);
    }

    [HttpGet("{competitionId:guid}")]
    public async Task<ActionResult<CompetitionAdminDetail>> GetCompetition(
        Guid competitionId,
        CancellationToken cancellationToken)
    {
        var competition = await dbContext.Competitions
            .AsNoTracking()
            .Include(x => x.Aliases)
            .SingleOrDefaultAsync(x => x.Id == competitionId, cancellationToken);
        return competition is null
            ? NotFound("Competition was not found.")
            : Ok(await BuildDetailAsync(competition, cancellationToken));
    }

    [HttpPost]
    public async Task<ActionResult<CompetitionAdminDetail>> CreateCompetition(
        [FromBody] CreateCompetitionAdminRequest request,
        CancellationToken cancellationToken)
    {
        (string Name, string Type, string? CountryCode, string? EloPoolKey, string SupportPolicy, string HomeAdvantagePolicy) values;
        try { values = Validate(request.Name, request.Type, request.CountryCode, request.EloPoolKey, request.SupportPolicy, request.HomeAdvantagePolicy); }
        catch (ArgumentException exception) { return BadRequest(exception.Message); }
        if (await dbContext.Competitions.AnyAsync(
                x => x.Name == values.Name && x.CountryCode == values.CountryCode, cancellationToken))
        {
            return Conflict("A competition with this name and country already exists.");
        }

        var competition = new Competition
        {
            Id = Guid.NewGuid(),
            Name = values.Name,
            Type = values.Type,
            CountryCode = values.CountryCode,
            EloPoolKey = values.EloPoolKey,
            Tier = Math.Max(0, request.Tier),
            IsActive = request.IsActive,
            MonitorGameGaps = request.MonitorGameGaps,
            SupportPolicy = values.SupportPolicy,
            HomeAdvantagePolicy = values.HomeAdvantagePolicy,
            CreatedAtUtc = DateTime.UtcNow
        };
        dbContext.Competitions.Add(competition);
        await dbContext.SaveChangesAsync(cancellationToken);
        return CreatedAtAction(nameof(GetCompetition), new { competitionId = competition.Id }, await BuildDetailAsync(competition, cancellationToken));
    }

    [HttpPatch("{competitionId:guid}")]
    public async Task<ActionResult<CompetitionAdminDetail>> UpdateCompetition(
        Guid competitionId,
        [FromBody] UpdateCompetitionAdminRequest request,
        CancellationToken cancellationToken)
    {
        var competition = await dbContext.Competitions
            .Include(x => x.Aliases)
            .SingleOrDefaultAsync(x => x.Id == competitionId, cancellationToken);
        if (competition is null) return NotFound("Competition was not found.");

        (string Name, string Type, string? CountryCode, string? EloPoolKey, string SupportPolicy, string HomeAdvantagePolicy) values;
        try { values = Validate(request.Name, request.Type, request.CountryCode, request.EloPoolKey, request.SupportPolicy, request.HomeAdvantagePolicy); }
        catch (ArgumentException exception) { return BadRequest(exception.Message); }
        if (await dbContext.Competitions.AnyAsync(
                x => x.Id != competitionId && x.Name == values.Name && x.CountryCode == values.CountryCode, cancellationToken))
        {
            return Conflict("A competition with this name and country already exists.");
        }

        competition.Name = values.Name;
        competition.Type = values.Type;
        competition.CountryCode = values.CountryCode;
        competition.EloPoolKey = values.EloPoolKey;
        competition.Tier = Math.Max(0, request.Tier);
        competition.IsActive = request.IsActive;
        competition.MonitorGameGaps = request.MonitorGameGaps;
        competition.SupportPolicy = values.SupportPolicy;
        competition.HomeAdvantagePolicy = values.HomeAdvantagePolicy;
        await dbContext.SaveChangesAsync(cancellationToken);
        return Ok(await BuildDetailAsync(competition, cancellationToken));
    }

    [HttpPost("{competitionId:guid}/aliases")]
    public async Task<ActionResult<CompetitionAdminDetail>> AddAlias(
        Guid competitionId,
        [FromBody] AddCompetitionAdminAliasRequest request,
        CancellationToken cancellationToken)
    {
        var competition = await dbContext.Competitions
            .Include(x => x.Aliases)
            .SingleOrDefaultAsync(x => x.Id == competitionId, cancellationToken);
        if (competition is null) return NotFound("Competition was not found.");

        string source;
        string aliasName;
        try
        {
            source = Required(request.Source, "Source", 50);
            aliasName = Required(request.AliasName, "Alias name", 200);
        }
        catch (ArgumentException exception) { return BadRequest(exception.Message); }
        var sourceCompetitionId = request.SourceCompetitionId?.Trim() ?? string.Empty;
        if (sourceCompetitionId.Length > 100) return BadRequest("Source competition ID cannot exceed 100 characters.");

        var existing = await dbContext.CompetitionAliases
            .Where(x => x.Source == source)
            .ToListAsync(cancellationToken);
        var conflict = existing.FirstOrDefault(x =>
            (!string.IsNullOrWhiteSpace(sourceCompetitionId) && x.SourceCompetitionId == sourceCompetitionId) ||
            Normalize(x.AliasName) == Normalize(aliasName));
        if (conflict is not null && conflict.CompetitionId != competitionId)
        {
            return Conflict("This source competition alias is already mapped to another competition.");
        }
        if (conflict is null)
        {
            dbContext.CompetitionAliases.Add(new CompetitionAlias
            {
                Id = Guid.NewGuid(),
                CompetitionId = competitionId,
                Source = source,
                SourceCompetitionId = sourceCompetitionId,
                AliasName = aliasName,
                CreatedAtUtc = DateTime.UtcNow
            });
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return Ok(await BuildDetailAsync(competition, cancellationToken));
    }

    [HttpDelete("{competitionId:guid}/aliases/{aliasId:guid}")]
    public async Task<ActionResult<CompetitionAdminDetail>> DeleteAlias(
        Guid competitionId,
        Guid aliasId,
        CancellationToken cancellationToken)
    {
        var alias = await dbContext.CompetitionAliases
            .SingleOrDefaultAsync(x => x.Id == aliasId && x.CompetitionId == competitionId, cancellationToken);
        if (alias is null) return NotFound("Alias was not found for this competition.");
        dbContext.CompetitionAliases.Remove(alias);
        await dbContext.SaveChangesAsync(cancellationToken);
        var competition = await dbContext.Competitions
            .AsNoTracking()
            .Include(x => x.Aliases)
            .SingleAsync(x => x.Id == competitionId, cancellationToken);
        return Ok(await BuildDetailAsync(competition, cancellationToken));
    }

    private async Task<CompetitionAdminDetail> BuildDetailAsync(Competition competition, CancellationToken cancellationToken)
    {
        var gameCount = await dbContext.Games.CountAsync(x => x.CompetitionId == competition.Id, cancellationToken);
        var openReviewCount = await dbContext.CurrentResultReviews.CountAsync(
            x => x.Status == "open" && x.SuggestedCompetitionName == competition.Name, cancellationToken);
        var aliases = competition.Aliases
            .OrderBy(x => x.Source)
            .ThenBy(x => x.AliasName)
            .Select(x => new CompetitionAdminAlias(
                x.Id,
                x.Source,
                string.IsNullOrWhiteSpace(x.SourceCompetitionId) ? null : x.SourceCompetitionId,
                x.AliasName,
                x.CreatedAtUtc,
                0,
                0))
            .ToList();
        return new CompetitionAdminDetail(
            competition.Id, competition.Name, competition.Type, competition.CountryCode,
            competition.EloPoolKey, competition.Tier, competition.IsActive, competition.MonitorGameGaps, competition.SupportPolicy,
            competition.HomeAdvantagePolicy, competition.CreatedAtUtc, gameCount, openReviewCount, aliases);
    }

    private static (string Name, string Type, string? CountryCode, string? EloPoolKey, string SupportPolicy, string HomeAdvantagePolicy) Validate(
        string name,
        string type,
        string? countryCode,
        string? eloPoolKey,
        string supportPolicy,
        string homeAdvantagePolicy)
    {
        var normalizedName = Required(name, "Name", 200);
        var normalizedType = CompetitionTypeCatalog.Normalize(type);
        var normalizedEloPoolKey = string.IsNullOrWhiteSpace(eloPoolKey)
            ? null
            : EloPoolKeys.Normalize(eloPoolKey);
        var normalizedPolicy = NormalizePolicy(supportPolicy) ?? throw new ArgumentException("Unknown support policy.");
        var normalizedHomeAdvantagePolicy = homeAdvantagePolicy?.Trim().ToLowerInvariant();
        if (!HomeAdvantagePolicies.IsValid(normalizedHomeAdvantagePolicy))
        {
            throw new ArgumentException("Unknown home-advantage policy.");
        }
        var normalizedCountry = CountryCodeCatalog.Normalize(countryCode);
        return (normalizedName, normalizedType, normalizedCountry, normalizedEloPoolKey, normalizedPolicy, normalizedHomeAdvantagePolicy!);
    }

    private static string Required(string? value, string label, int maxLength)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) throw new ArgumentException($"{label} is required.");
        if (trimmed.Length > maxLength) throw new ArgumentException($"{label} cannot exceed {maxLength} characters.");
        return trimmed;
    }

    private static string? NormalizePolicy(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return CompetitionSupportPolicies.IsValid(normalized) ? normalized : null;
    }

    private static string Normalize(string value) =>
        Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]+", " ").Trim();

}

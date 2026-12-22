using Apps.ServiceNow.Constants;
using Apps.ServiceNow.Models.Dtos;
using Apps.ServiceNow.Models.Polling;
using Apps.ServiceNow.Models.Requests;
using Apps.ServiceNow.Models.Responses;
using Apps.ServiceNow.Utils;
using Blackbird.Applications.SDK.Blueprints;
using Blackbird.Applications.Sdk.Common;
using Blackbird.Applications.Sdk.Common.Invocation;
using Blackbird.Applications.Sdk.Common.Polling;

namespace Apps.ServiceNow.Events;

[PollingEventList]
public class ArticlePollingList(InvocationContext invocationContext) : Invocable(invocationContext)
{
    private const string ArticleFields = TableFields.Article;

    private const string StatusFields = "sys_id,number,short_description,workflow_state,language,kb_knowledge_base,sys_updated_on";

    [BlueprintEventDefinition(BlueprintEvent.ContentCreatedOrUpdated)]
    [PollingEvent("On article created or updated",
        Description = "Triggered on an interval for knowledge articles created or updated since the previous poll. Each article starts its own flight."), MultipleEvents]
    public async Task<PollingEventResponse<PollingMemory, List<ArticleEventItem>>> OnArticlesCreatedOrUpdated(
        PollingEventRequest<PollingMemory> request,
        [PollingEventParameter] ArticleCreatedOrUpdatedFilter filter)
    {
        if (request.Memory?.LastPollingTime is null)
            return PollingBaseline.Create<List<ArticleEventItem>>();

        var since = ServiceNowDate.ToUtc(request.Memory.LastPollingTime.Value);

        var clauses = BuildArticleScopeClauses(filter.ArticleId, filter.Language, filter.KnowledgeBaseIds, filter.IgnoreTranslations);
        clauses.Add($"sys_updated_on>{ServiceNowDate.Format(since)}");
        clauses.Add("ORDERBYsys_updated_on");

        var query = new Dictionary<string, string>
        {
            ["sysparm_query"] = string.Join("^", clauses),
            ["sysparm_fields"] = ArticleFields
        };

        var dtos = await Client.SearchTableAsync<ArticleDto>(ApiEndpoints.KnowledgeTable, query);
        
        var filterTags = (filter.AllTagIds ?? [])
            .Concat(filter.AnyTagIds ?? [])
            .Concat(filter.ExcludeTagIds ?? [])
            .Distinct()
            .ToList();

        if (filterTags.Count > 0)
        {
            var tagMap = await Client.GetArticleTagsAsync(dtos.Select(d => d.SysId).ToList(), filterTags);

            dtos = dtos.Where(d => TagHelper.MatchesTagFilter(
                    tagMap.GetValueOrDefault(d.SysId, []),
                    filter.AllTagIds?.ToList(), 
                    filter.AnyTagIds?.ToList(), 
                    filter.ExcludeTagIds?.ToList()))
                .ToList();
        }

        var items = dtos
            .Select(dto => new ArticleEventItem(dto, ClassifyEventType(dto, since)))
            .ToList();

        return new PollingEventResponse<PollingMemory, List<ArticleEventItem>>
        {
            FlyBird = items.Count > 0,
            Memory = new PollingMemory { LastPollingTime = DateTime.UtcNow },
            Result = items.Count > 0 ? items : null
        };
    }

    [PollingEvent("On article status changed",
        Description = "Triggered on an interval for knowledge articles whose workflow state (draft, review, published, retired) changed since the previous poll. Each article starts its own flight."), MultipleEvents]
    public async Task<PollingEventResponse<ArticleStatePollingMemory, List<ArticleStatusChangeItem>>> OnArticleStatusChanged(
        PollingEventRequest<ArticleStatePollingMemory> request,
        [PollingEventParameter] ArticleStatusChangedFilter filter)
    {
        var clauses = BuildArticleScopeClauses(filter.ArticleId, filter.Language, filter.KnowledgeBaseIds, filter.IgnoreTranslations);
        var query = new Dictionary<string, string> { ["sysparm_fields"] = StatusFields };
        if (clauses.Count > 0)
            query["sysparm_query"] = string.Join("^", clauses);

        var dtos = await Client.SearchTableAsync<ArticleDto>(ApiEndpoints.KnowledgeTable, query);
        var snapshot = dtos
            .GroupBy(d => d.SysId)
            .ToDictionary(g => g.Key, g => g.Last());
        var currentStates = snapshot.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.WorkflowState ?? string.Empty);

        if (request.Memory?.LastPollingTime is null)
            return new PollingEventResponse<ArticleStatePollingMemory, List<ArticleStatusChangeItem>>
            {
                FlyBird = false,
                Memory = new ArticleStatePollingMemory { LastPollingTime = DateTime.UtcNow, ArticleStates = currentStates },
                Result = null
            };

        var wantedStatuses = filter.Statuses?.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        var changes = new List<ArticleStatusChangeItem>();

        foreach (var (id, dto) in snapshot)
        {
            if (!request.Memory.ArticleStates.TryGetValue(id, out var previous))
                continue;

            var current = dto.WorkflowState ?? string.Empty;
            if (string.Equals(previous, current, StringComparison.OrdinalIgnoreCase))
                continue;

            if (wantedStatuses is { Count: > 0 } &&
                !wantedStatuses.Contains(current, StringComparer.OrdinalIgnoreCase))
                continue;

            changes.Add(new ArticleStatusChangeItem(dto, previous));
        }

        return new PollingEventResponse<ArticleStatePollingMemory, List<ArticleStatusChangeItem>>
        {
            FlyBird = changes.Count > 0,
            Memory = new ArticleStatePollingMemory { LastPollingTime = DateTime.UtcNow, ArticleStates = currentStates },
            Result = changes.Count > 0 ? changes : null
        };
    }

    private static List<string> BuildArticleScopeClauses(
        string? articleId, string? language, IEnumerable<string>? knowledgeBaseIds, bool? ignoreTranslations)
    {
        var clauses = new List<string>();

        if (!string.IsNullOrWhiteSpace(articleId))
            clauses.Add($"sys_id={articleId}");
        if (!string.IsNullOrWhiteSpace(language))
            clauses.Add($"language={language}");

        var kbIds = knowledgeBaseIds?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        if (kbIds is { Count: > 0 })
            clauses.Add($"kb_knowledge_baseIN{string.Join(",", kbIds)}");

        // A translation is a kb_knowledge record whose 'parent' points at the article it was translated from.
        if (ignoreTranslations == true)
            clauses.Add("parentISEMPTY");

        return clauses;
    }

    private static string ClassifyEventType(ArticleDto dto, DateTime since)
    {
        var created = ServiceNowDate.Parse(dto.CreatedOn);
        return created.HasValue && created.Value > since ? "created" : "updated";
    }
}

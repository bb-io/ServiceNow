using System.Reflection;
using Apps.ServiceNow.Constants;
using Apps.ServiceNow.Events;
using Apps.ServiceNow.Models.Polling;
using Apps.ServiceNow.Models.Requests;
using Blackbird.Applications.SDK.Blueprints;
using Blackbird.Applications.SDK.Blueprints.Interfaces.CMS;
using Blackbird.Applications.Sdk.Common;
using Blackbird.Applications.Sdk.Common.Authentication;
using Blackbird.Applications.Sdk.Common.Invocation;
using Blackbird.Applications.Sdk.Common.Polling;
using Tests.ServiceNow.Base;

namespace Tests.ServiceNow.Events;

[TestClass]
public class MultiflightEventsTests
{
    private static readonly DateTime LastPollingTime = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    private static InvocationContext CreateContext(FakeApiServer server) => new()
    {
        AuthenticationCredentialsProviders =
        [
            new AuthenticationCredentialsProvider(CredsNames.InstanceUrl, server.Url),
            new AuthenticationCredentialsProvider(CredsNames.Username, "user"),
            new AuthenticationCredentialsProvider(CredsNames.Password, "password")
        ]
    };

    private static IEnumerable<object[]> PollingEventMethods => typeof(ArticlePollingList).Assembly.GetTypes()
        .SelectMany(type => type.GetMethods())
        .Where(method => method.GetCustomAttribute<PollingEventAttribute>() is not null)
        .Select(method => new object[] { method.DeclaringType!, method.Name });

    [TestMethod]
    [DynamicData(nameof(PollingEventMethods))]
    public void PollingEvent_StartsOneFlightPerItem(Type eventList, string methodName)
    {
        var method = eventList.GetMethod(methodName)!;
        var outputType = GetOutputType(method);

        Assert.IsNotNull(method.GetCustomAttribute<MultipleEventsAttribute>());
        Assert.IsTrue(outputType.IsGenericType && outputType.GetGenericTypeDefinition() == typeof(List<>), $"Output is {outputType.Name}");
    }

    [TestMethod]
    [DynamicData(nameof(PollingEventMethods))]
    public async Task PollingEvent_FirstPoll_OnlyStoresBaseline(Type eventList, string methodName)
    {
        using var server = new FakeApiServer(_ => """{"result":[]}""");
        var method = eventList.GetMethod(methodName)!;
        var arguments = method.GetParameters().Select(p => Activator.CreateInstance(p.ParameterType)).ToArray();

        dynamic poll = method.Invoke(Activator.CreateInstance(eventList, CreateContext(server)), arguments)!;
        var response = await poll;

        Assert.IsFalse((bool)response.FlyBird);
        Assert.IsNotNull((object?)response.Memory);
    }

    [TestMethod]
    public void BlueprintEvent_ReturnsSingleContentItems()
    {
        var method = typeof(ArticlePollingList).GetMethod(nameof(ArticlePollingList.OnArticlesCreatedOrUpdated))!;
        var blueprint = method.GetCustomAttributesData().Single(x => x.AttributeType == typeof(BlueprintEventDefinitionAttribute));

        Assert.AreEqual(BlueprintEvent.ContentCreatedOrUpdated, (BlueprintEvent)blueprint.ConstructorArguments.Single().Value!);
        Assert.IsTrue(typeof(IDownloadContentInput).IsAssignableFrom(GetOutputType(method).GetGenericArguments().Single()));
    }

    [TestMethod]
    public async Task OnArticlesCreatedOrUpdated_SeveralArticles_ReturnsEachWithItsDetails()
    {
        using var server = new FakeApiServer(_ => """
            {"result":[
                {"sys_id":"a1","number":"KB1","short_description":"New","workflow_state":"draft","language":"en","article_type":"text",
                 "kb_knowledge_base":{"value":"base"},"kb_category":{"value":"category"},"author":{"value":"author"},
                 "sys_created_on":"2026-01-01 10:05:00","sys_updated_on":"2026-01-01 10:06:00"},
                {"sys_id":"a2","number":"KB2","sys_created_on":"2025-01-01 10:00:00","sys_updated_on":"2026-01-01 10:07:00"}
            ]}
            """);
        var request = new PollingEventRequest<PollingMemory> { Memory = new PollingMemory { LastPollingTime = LastPollingTime } };

        var response = await new ArticlePollingList(CreateContext(server)).OnArticlesCreatedOrUpdated(request, new ArticleCreatedOrUpdatedFilter());

        Assert.IsTrue(response.FlyBird);
        CollectionAssert.AreEqual(new[] { "a1", "a2" }, response.Result!.Select(article => article.ContentId).ToArray());
        CollectionAssert.AreEqual(new[] { "created", "updated" }, response.Result!.Select(article => article.EventType).ToArray());

        var article = response.Result![0];
        Assert.AreEqual("KB1", article.Number);
        Assert.AreEqual("New", article.Title);
        Assert.AreEqual("draft", article.State);
        Assert.AreEqual("base", article.KnowledgeBaseId);
        Assert.AreEqual("category", article.CategoryId);
        Assert.AreEqual("author", article.AuthorId);
        Assert.AreEqual("en", article.Language);
        Assert.AreEqual("text", article.ArticleType);
        Assert.IsNotNull(article.CreatedAt);
        Assert.IsNotNull(article.UpdatedAt);
    }

    [TestMethod]
    public async Task OnArticleStatusChanged_OnlyChangedArticlesStartFlights()
    {
        using var server = new FakeApiServer(_ => """
            {"result":[{"sys_id":"a1","workflow_state":"published"},{"sys_id":"a2","workflow_state":"draft"}]}
            """);
        var request = new PollingEventRequest<ArticleStatePollingMemory>
        {
            Memory = new ArticleStatePollingMemory
            {
                LastPollingTime = LastPollingTime,
                ArticleStates = new Dictionary<string, string> { ["a1"] = "draft", ["a2"] = "draft" }
            }
        };

        var response = await new ArticlePollingList(CreateContext(server)).OnArticleStatusChanged(request, new ArticleStatusChangedFilter());

        Assert.IsTrue(response.FlyBird);
        var change = response.Result!.Single();
        Assert.AreEqual("a1", change.ArticleId);
        Assert.AreEqual("draft", change.PreviousState);
        Assert.AreEqual("published", change.NewState);
    }

    [TestMethod]
    public async Task OnNewIncidentComment_SeveralComments_ReturnsEachWithItsIncident()
    {
        using var server = new FakeApiServer(_ => """
            {"result":[
                {"sys_id":"c1","element_id":"i1","value":"First","sys_created_by":"user","sys_created_on":"2026-01-01 10:05:00"},
                {"sys_id":"c2","element_id":"i1","value":"Second","sys_created_by":"user","sys_created_on":"2026-01-01 10:06:00"}
            ]}
            """);
        var request = new PollingEventRequest<PollingMemory> { Memory = new PollingMemory { LastPollingTime = LastPollingTime } };

        var response = await new IncidentPollingList(CreateContext(server)).OnNewIncidentComment(request);

        Assert.IsTrue(response.FlyBird);
        CollectionAssert.AreEqual(new[] { "c1", "c2" }, response.Result!.Select(comment => comment.CommentId).ToArray());
        Assert.IsTrue(response.Result!.All(comment => comment.IncidentId == "i1"));
    }

    private static Type GetOutputType(MethodInfo method) =>
        method.ReturnType.GetGenericArguments().Single().GetGenericArguments().Last();
}

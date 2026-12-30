using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Identity;
using GosKnowledge;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

public sealed class ApiTests
{
    private static readonly WebApplicationFactoryClientOptions ClientOptions = new()
    {
        BaseAddress = new Uri("https://localhost")
    };

    [Fact]
    public async Task AdminWritesRequireAuthenticationAndCsrf()
    {
        await using var app = new App();
        using var client = app.CreateClient(ClientOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/admin/categories", new { name = "Services" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/session/login", new { username = "operator" })).StatusCode);
        await SignInAsync(app, client);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/admin/categories", new { name = "Services" })).StatusCode);
        client.DefaultRequestHeaders.Add("X-CSRF-Token", await GetCsrfAsync(client));
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/admin/categories", new { name = " Services " })).StatusCode);
        Assert.Contains("Services", await client.GetStringAsync("/api/categories"));
    }

    [Fact]
    public async Task UploadRequiresApprovalAndFailedBlobIsNotEligible()
    {
        await using var app = new App();
        using var client = app.CreateClient(ClientOptions);
        var (category, _) = await app.SeedAsync();
        await SignInAsync(app, client);
        client.DefaultRequestHeaders.Add("X-CSRF-Token", await GetCsrfAsync(client));
        using var rejected = Upload(category, false);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/admin/documents", rejected)).StatusCode);
        using var approved = Upload(category, true);
        var response = await client.PostAsync("/api/admin/documents", approved);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("private blob error", await response.Content.ReadAsStringAsync());
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KnowledgeDb>();
        Assert.Single(await db.Documents.Where(d => !d.Uploaded).ToListAsync());
    }

    [Fact]
    public async Task AnonymousQuestionsOnlySendEligibleEvidenceFromRequestedCategory()
    {
        await using var app = new App();
        using var client = app.CreateClient(ClientOptions);
        var (first, second) = await app.SeedAsync();
        app.Passages = [new(Guid.NewGuid(), first, "Not catalogued"), .. app.Passages];
        var response = await client.PostAsJsonAsync("/api/ask", new { question = "What is the fact?", categoryId = first });
        Assert.Equal(first, app.RequestedCategory);
        Assert.Single(app.SentEvidence);
        Assert.Equal("Agriculture.txt", app.SentEvidence[0].Title);
        var result = await response.Content.ReadFromJsonAsync<AnswerDto>();
        Assert.Equal("Agriculture.txt", Assert.Single(result!.Sources).Title);
        app.AgentCalled = false;
        app.Passages = app.Passages.Where(p => p.CategoryId == first).ToArray();
        var empty = await client.PostAsJsonAsync("/api/ask", new { question = "What is the fact?", categoryId = second });
        Assert.Empty((await empty.Content.ReadFromJsonAsync<AnswerDto>())!.Sources);
        Assert.False(app.AgentCalled);
        await client.PostAsJsonAsync("/api/ask", new { question = "What is the fact?" });
        Assert.Null(app.RequestedCategory);
        Assert.True(app.AgentCalled);
    }

    [Fact]
    public async Task LibraryListsEachCategoryWithItsDocumentsForAdminsOnly()
    {
        await using var app = new App();
        using var client = app.CreateClient(ClientOptions);
        var (_, second) = await app.SeedAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/library")).StatusCode);
        await SignInAsync(app, client);
        var library = await client.GetFromJsonAsync<JsonElement>("/api/admin/library");
        Assert.Equal(["Agriculture", "Education"], library.EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        var documents = library[0].GetProperty("documents");
        Assert.Equal("Agriculture.txt", Assert.Single(documents.EnumerateArray()).GetProperty("title").GetString());
        Assert.Equal(second.ToString(), library[1].GetProperty("id").GetString());
    }

    [Fact]
    public async Task DeletingCategoryRequiresCsrfAndIsBlockedWhileItHasDocuments()
    {
        await using var app = new App();
        using var client = app.CreateClient(ClientOptions);
        var (first, _) = await app.SeedAsync();
        await SignInAsync(app, client);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync($"/api/admin/categories/{first}")).StatusCode);
        client.DefaultRequestHeaders.Add("X-CSRF-Token", await GetCsrfAsync(client));
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/admin/categories/{first}")).StatusCode);
        var created = await (await client.PostAsJsonAsync("/api/admin/categories", new { name = "Empty" })).Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/admin/categories/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/admin/categories/{id}")).StatusCode);
        var names = (await client.GetFromJsonAsync<JsonElement>("/api/categories")).EnumerateArray().Select(c => c.GetProperty("name").GetString());
        Assert.Equal(["Agriculture", "Education"], names);
    }

    [Fact]
    public void SearchResultWithWrongCategoryIsRejected()
    {
        using var response = JsonDocument.Parse("""
            {
              "activity": [{"type":"searchIndex","id":4,"knowledgeSourceName":"public"}],
              "references": [{"type":"searchIndex","activitySource":4,"sourceData":{
                "document_id":"b7d5d221-0db9-4c53-9958-e711e62b83fa",
                "category_id":"aa751b00-163d-4c27-aac5-ffb36b780d1a","chunk":"Example text"
              }}]
            }
            """);
        Assert.Single(FoundryIq.ReadPassages(response.RootElement, "public", null));
        Assert.Throws<CloudResponseException>(() => FoundryIq.ReadPassages(response.RootElement, "public", Guid.NewGuid()));
        Assert.Throws<CloudResponseException>(() => FoundryIq.ReadPassages(response.RootElement, "another-source", null));
    }

    [Fact]
    public async Task SearchRequestUsesCategoryFilterAndOmitsItForAllCategories()
    {
        var config = new ConfigurationManager();
        config["FoundryIq:Endpoint"] = "https://example.invalid";
        config["FoundryIq:KnowledgeBase"] = "public-base";
        config["FoundryIq:KnowledgeSource"] = "public";
        config["FoundryIq:ApiKey"] = Guid.NewGuid().ToString();
        using var handler = new SearchHandler();
        using var client = new HttpClient(handler);
        var iq = new FoundryIq(client, config, new DefaultAzureCredential());
        var category = Guid.NewGuid();
        Assert.Empty(await iq.RetrieveAsync("A question", category, default));
        using var selected = JsonDocument.Parse(handler.Body);
        Assert.Equal($"category_id eq '{category:D}'",
            selected.RootElement.GetProperty("knowledgeSourceParams")[0].GetProperty("filterAddOn").GetString());
        Assert.Empty(await iq.RetrieveAsync("A question", null, default));
        using var all = JsonDocument.Parse(handler.Body);
        Assert.False(all.RootElement.GetProperty("knowledgeSourceParams")[0].TryGetProperty("filterAddOn", out _));
    }

    private sealed class SearchHandler : HttpMessageHandler
    {
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"activity":[{"type":"searchIndex","id":0,"knowledgeSourceName":"public"}],"references":[]}""")
            };
        }
    }

    private static async Task SignInAsync(App app, HttpClient client)
    {
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var user = new IdentityUser("operator");
        var testPassword = $"{Guid.NewGuid():N}A1!";
        Assert.True((await users.CreateAsync(user, testPassword)).Succeeded);
        Assert.True((await roles.CreateAsync(new IdentityRole("Admin"))).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, "Admin")).Succeeded);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/session/login")
        {
            Content = JsonContent.Create(new { username = user.UserName, password = testPassword })
        };
        request.Headers.Add("X-CSRF-Token", await GetCsrfAsync(client));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(request)).StatusCode);
    }

    private static async Task<string> GetCsrfAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/session")).GetProperty("csrfToken").GetString()!;

    private static MultipartFormDataContent Upload(Guid category, bool approved)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(category.ToString()), "categoryId");
        form.Add(new StringContent(approved ? "true" : "false"), "approvedForPublicRelease");
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("A valid text document.")), "file", "test.txt");
        return form;
    }

    private sealed class App : WebApplicationFactory<Program>, IFoundryIq, IAgent, IDocumentStore
    {
        public IReadOnlyList<Passage> Passages { get; set; } = [];
        public IReadOnlyList<Evidence> SentEvidence { get; private set; } = [];
        public Guid? RequestedCategory { get; private set; }
        public bool AgentCalled { get; set; }
        private readonly string database = Guid.NewGuid().ToString();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDbContextOptionsConfiguration<KnowledgeDb>>();
                services.AddDbContext<KnowledgeDb>(options => options.UseInMemoryDatabase(database));
                services.RemoveAll<IFoundryIq>();
                services.AddSingleton<IFoundryIq>(this);
                services.RemoveAll<IAgent>();
                services.AddSingleton<IAgent>(this);
                services.RemoveAll<IDocumentStore>();
                services.AddSingleton<IDocumentStore>(this);
            });
        }

        public async Task<(Guid, Guid)> SeedAsync()
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<KnowledgeDb>();
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            db.Categories.AddRange(new Category { Id = first, Name = "Agriculture", NormalizedName = "AGRICULTURE" },
                new Category { Id = second, Name = "Education", NormalizedName = "EDUCATION" });
            var docs = new[] { MakeDocument(first, "Agriculture.txt"), MakeDocument(second, "Education.txt") };
            db.Documents.AddRange(docs);
            await db.SaveChangesAsync();
            Passages = docs.Select(d => new Passage(d.Id, d.CategoryId, "A distinctive fact.")).ToArray();
            return (first, second);
        }

        private static KnowledgeDocument MakeDocument(Guid category, string title) =>
            new() { Id = Guid.NewGuid(), CategoryId = category, Title = title, BlobName = Guid.NewGuid().ToString(), UploadedBy = "test", Uploaded = true };

        public Task<IReadOnlyList<Passage>> RetrieveAsync(string question, Guid? category, CancellationToken ct)
        {
            RequestedCategory = category;
            return Task.FromResult(Passages);
        }

        public Task<string> AnswerAsync(string question, IReadOnlyList<Evidence> evidence, CancellationToken ct)
        {
            AgentCalled = true;
            SentEvidence = evidence;
            return Task.FromResult("A distinctive fact [1].");
        }

        public Task PutAsync(KnowledgeDocument document, Stream content, string mediaType, CancellationToken ct) =>
            throw new RequestFailedException(500, "private blob error");
    }
}

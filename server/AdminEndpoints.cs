using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace GosKnowledge;

public sealed class RequireCsrf(IAntiforgery antiforgery) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (!context.HttpContext.Request.Headers.ContainsKey("X-CSRF-Token") ||
            !await antiforgery.IsRequestValidAsync(context.HttpContext))
            return Results.Problem("Refresh the page and try again.", statusCode: 400);
        return await next(context);
    }
}

public static class AdminEndpoints
{
    public sealed record LoginRequest(string? Username, string? Password);
    public sealed record CategoryRequest(string? Name);
    public sealed record LibraryDocument(Guid Id, string Title, DateTimeOffset UploadedAt, string? UploadedBy, bool Uploaded);
    public sealed record LibraryCategory(Guid Id, string Name, IReadOnlyList<LibraryDocument> Documents);

    public static async Task<List<LibraryCategory>> LibraryAsync(KnowledgeDb db, CancellationToken ct)
    {
        var categories = await db.Categories.AsNoTracking().OrderBy(c => c.Name).Select(c => new { c.Id, c.Name }).ToListAsync(ct);
        var documents = await (
            from d in db.Documents.AsNoTracking()
            join u in db.Users on d.UploadedBy equals u.Id into users
            from u in users.DefaultIfEmpty()
            select new { d.CategoryId, Document = new LibraryDocument(d.Id, d.Title, d.UploadedAt, u == null ? null : u.UserName, d.Uploaded) }
        ).ToListAsync(ct);
        var byCategory = documents.ToLookup(x => x.CategoryId, x => x.Document);
        return categories.Select(c => new LibraryCategory(c.Id, c.Name,
            byCategory[c.Id].OrderByDescending(d => d.UploadedAt).ToList())).ToList();
    }

    public static async Task<IResult> LoginAsync(LoginRequest request, SignInManager<IdentityUser> signIn)
    {
        if (request.Username?.Trim() is not { Length: > 0 and <= 256 } name ||
            request.Password is not { Length: > 0 and <= 1024 } password)
            return InvalidLogin();
        var user = await signIn.UserManager.FindByNameAsync(name);
        if (user is null || !await signIn.UserManager.IsInRoleAsync(user, "Admin"))
            return InvalidLogin();
        var result = await signIn.PasswordSignInAsync(user, password, isPersistent: false, lockoutOnFailure: true);
        return result.Succeeded ? Results.NoContent() : InvalidLogin();
    }

    private static IResult InvalidLogin() => Results.Problem("Sign-in failed. Check your credentials or try again later.", statusCode: 401);

    public static async Task<IResult> AddCategoryAsync(CategoryRequest request, KnowledgeDb db, CancellationToken ct)
    {
        var name = request.Name?.Trim().Normalize(NormalizationForm.FormKC).Trim();
        if (name is not { Length: > 0 and <= 80 } || name.Any(char.IsControl))
            return Results.Problem("Enter a category name between 1 and 80 characters.", statusCode: 400);
        var category = new Category { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant() };
        db.Categories.Add(category);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return Results.Problem("That category already exists.", statusCode: 409);
        }
        return Results.Json(new CategoryDto(category.Id, category.Name), statusCode: 201);
    }

    public static async Task<IResult> DeleteCategoryAsync(Guid id, KnowledgeDb db, CancellationToken ct)
    {
        var category = await db.Categories.FindAsync([id], ct);
        if (category is null)
            return Results.Problem("That category no longer exists.", statusCode: 404);
        if (await db.Documents.AnyAsync(d => d.CategoryId == id, ct))
            return CategoryInUse();
        db.Categories.Remove(category);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 547 })
        {
            return CategoryInUse();
        }
        return Results.NoContent();
    }

    private static IResult CategoryInUse() =>
        Results.Problem("This category has documents. Remove its documents before deleting it.", statusCode: 409);
}

public static class AdminSetup
{
    public static async Task CreateAsync(IServiceProvider services, string username)
    {
        if (Console.IsInputRedirected)
            throw new InvalidOperationException("Run the command in an interactive terminal.");
        using var scope = services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        if (await users.FindByNameAsync(username) is not null)
            throw new InvalidOperationException("This username already exists.");
        if (!await roles.RoleExistsAsync("Admin"))
            Check(await roles.CreateAsync(new IdentityRole("Admin")));

        var password = ReadPassword("Password: ");
        if (password != ReadPassword("Confirm password: "))
            throw new InvalidOperationException("Passwords do not match.");
        var db = scope.ServiceProvider.GetRequiredService<KnowledgeDb>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var user = new IdentityUser(username);
        Check(await users.CreateAsync(user, password));
        Check(await users.AddToRoleAsync(user, "Admin"));
        await transaction.CommitAsync();
        Console.WriteLine("Administrator created.");
    }

    private static string ReadPassword(string prompt)
    {
        Console.Write(prompt);
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace && text.Length > 0) text.Length--;
            else if (!char.IsControl(key.KeyChar) && text.Length < 1024) text.Append(key.KeyChar);
        }
        Console.WriteLine();
        return text.ToString();
    }

    private static void Check(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join(" ", result.Errors.Select(x => x.Description)));
    }
}

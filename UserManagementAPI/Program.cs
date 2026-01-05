using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using UserManagementAPI.Models;
using UserManagementAPI.Middleware;

var builder = WebApplication.CreateBuilder(args);

// Swagger/OpenAPI
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// ProblemDetails-style errors (good practice for APIs)
builder.Services.AddProblemDetails();

var app = builder.Build();

// 1) Error-handling middleware FIRST
app.UseMiddleware<GlobalErrorHandlingMiddleware>();

// 2) Authentication middleware NEXT
app.UseMiddleware<SimpleTokenAuthMiddleware>();

// 3) Logging middleware LAST (as requested)
app.UseMiddleware<RequestResponseLoggingMiddleware>();


// Global exception handler (prevents crashes from unhandled exceptions)
app.UseExceptionHandler(exceptionApp =>
{
    exceptionApp.Run(async context =>
    {
        var feature = context.Features.Get<IExceptionHandlerFeature>();
        var ex = feature?.Error;

        // You would log ex here (ILogger) in a real app
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/problem+json";

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status500InternalServerError,
            Title = "An unexpected error occurred.",
            Detail = "The server encountered an error while processing the request."
        };

        await context.Response.WriteAsJsonAsync(problem);
    });
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();

// -------------------- In-memory store with basic indexing --------------------
// Use ConcurrentDictionary to avoid race issues when multiple requests happen concurrently.
var usersById = new ConcurrentDictionary<int, User>();
var idByEmail = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

var seed1 = new User { Id = 1, FirstName = "Alice", LastName = "Rossi", Email = "alice.rossi@techhive.local", Department = "HR", Role = "Analyst", IsActive = true };
var seed2 = new User { Id = 2, FirstName = "Marco", LastName = "Bianchi", Email = "marco.bianchi@techhive.local", Department = "IT", Role = "Admin", IsActive = true };

usersById[seed1.Id] = seed1;
usersById[seed2.Id] = seed2;
idByEmail[seed1.Email] = seed1.Id;
idByEmail[seed2.Email] = seed2.Id;

int nextId = usersById.Keys.Max() + 1;
object idLock = new();

// -------------------- Validation helpers --------------------
var emailRegex = new Regex(
    @"^[^@\s]+@[^@\s]+\.[^@\s]+$",
    RegexOptions.Compiled | RegexOptions.CultureInvariant);

string Normalize(string? s) => (s ?? "").Trim();

IResult? ValidateUser(User u)
{
    u.FirstName = Normalize(u.FirstName);
    u.LastName  = Normalize(u.LastName);
    u.Email     = Normalize(u.Email);
    u.Department = Normalize(u.Department);
    u.Role       = Normalize(u.Role);

    if (string.IsNullOrWhiteSpace(u.FirstName))
        return Results.BadRequest(new { error = "FirstName is required." });

    if (string.IsNullOrWhiteSpace(u.LastName))
        return Results.BadRequest(new { error = "LastName is required." });

    if (string.IsNullOrWhiteSpace(u.Email))
        return Results.BadRequest(new { error = "Email is required." });

    if (!emailRegex.IsMatch(u.Email))
        return Results.BadRequest(new { error = "Email format is invalid." });

    return null;
}

// -------------------- Endpoints --------------------

// GET: list users (optional filter by active)
// Performance: O(n) scan is expected for list; we avoid extra allocations when not filtering.
app.MapGet("/users", (bool? active) =>
{
    IEnumerable<User> result = usersById.Values;

    if (active is not null)
        result = result.Where(u => u.IsActive == active.Value);

    // Return stable ordering by Id for consistent client behavior
    return Results.Ok(result.OrderBy(u => u.Id));
});

// GET: specific user by ID (no crash if missing)
app.MapGet("/users/{id:int}", (int id) =>
{
    if (!usersById.TryGetValue(id, out var user))
        return Results.NotFound(new ProblemDetails { Status = 404, Title = "Not Found", Detail = $"User with id {id} does not exist." });

    return Results.Ok(user);
});

// POST: add new user (validation + duplicate email check)
app.MapPost("/users", ([FromBody] User newUser) =>
{
    var err = ValidateUser(newUser);
    if (err is not null) return err;

    // Prevent duplicate email
    if (idByEmail.ContainsKey(newUser.Email))
        return Results.Conflict(new ProblemDetails { Status = 409, Title = "Conflict", Detail = "A user with this Email already exists." });

    int id;
    lock (idLock)
    {
        id = nextId++;
    }

    newUser.Id = id;

    // Insert into both indexes atomically-ish; handle rare race
    if (!usersById.TryAdd(newUser.Id, newUser))
        return Results.Problem("Failed to create user. Please retry.", statusCode: 500);

    if (!idByEmail.TryAdd(newUser.Email, newUser.Id))
    {
        // rollback user insert if email insert fails
        usersById.TryRemove(newUser.Id, out _);
        return Results.Conflict(new ProblemDetails { Status = 409, Title = "Conflict", Detail = "A user with this Email already exists." });
    }

    return Results.Created($"/users/{newUser.Id}", newUser);
});

// PUT: update existing user (validation + unique email, safe lookups)
app.MapPut("/users/{id:int}", (int id, [FromBody] User update) =>
{
    if (!usersById.TryGetValue(id, out var existing))
        return Results.NotFound(new ProblemDetails { Status = 404, Title = "Not Found", Detail = $"User with id {id} does not exist." });

    var err = ValidateUser(update);
    if (err is not null) return err;

    // If email changes, enforce uniqueness and update email index
    var oldEmail = existing.Email;

    if (!string.Equals(oldEmail, update.Email, StringComparison.OrdinalIgnoreCase))
    {
        if (idByEmail.TryGetValue(update.Email, out var otherId) && otherId != id)
            return Results.Conflict(new ProblemDetails { Status = 409, Title = "Conflict", Detail = "Another user already uses this Email." });

        // Update the email index: remove old, add new
        idByEmail.TryRemove(oldEmail, out _);
        idByEmail[update.Email] = id;
    }

    // Update fields
    existing.FirstName = update.FirstName;
    existing.LastName = update.LastName;
    existing.Email = update.Email;
    existing.Department = update.Department;
    existing.Role = update.Role;
    existing.IsActive = update.IsActive;

    return Results.Ok(existing);
});

// DELETE: remove user (safe missing handling + remove from email index)
app.MapDelete("/users/{id:int}", (int id) =>
{
    if (!usersById.TryRemove(id, out var removed))
        return Results.NotFound(new ProblemDetails { Status = 404, Title = "Not Found", Detail = $"User with id {id} does not exist." });

    if (!string.IsNullOrWhiteSpace(removed.Email))
        idByEmail.TryRemove(removed.Email, out _);

    return Results.NoContent();
});

app.Run();

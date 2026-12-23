using __Service__.Messaging;

namespace __Service__;

// These endpoints have no sign-in yet. Add authentication before exposing them outside a trusted network.
public static class Endpoints
{
    public static void Map__Entity__Endpoints(this WebApplication app)
    {
        var group = app.MapGroup("/__route__").WithTags("__Entity__");

        group.MapPost("/", async (Contracts.__Entity__ item, IStore store, IPublisher publisher, CancellationToken ct) =>
        {
            if (EqualityComparer<__IdType__>.Default.Equals(item.__Id__, __EmptyId__))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["__Id__"] = ["An ID is required."] });

            // Refuse data that Avro can't hold now, not later when the message is sent.
            if (publisher.FindProblem(item) is { } problem)
                return Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);

            return await store.TryAddAsync(item, publish: true, ct)
                ? Results.Created($"/__route__/{Uri.EscapeDataString(item.__Id__.ToString()!)}", item)
                : Results.Problem("This ID already exists.", statusCode: StatusCodes.Status409Conflict);
        });

        group.MapGet("/{id}", async (__IdType__ id, IStore store, CancellationToken ct) =>
            await store.GetAsync(id, ct) is { } item ? Results.Ok(item) : Results.NotFound());

        group.MapGet("/", async (IStore store, CancellationToken ct, int skip = 0, int take = 50) =>
            Results.Ok(await store.ListAsync(Math.Max(0, skip), Math.Clamp(take, 1, 100), ct)));
    }
}

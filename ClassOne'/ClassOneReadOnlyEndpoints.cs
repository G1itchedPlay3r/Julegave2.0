using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace ClassOne_;

public static class ClassOneReadOnlyEndpoints
{
    public static IEndpointRouteBuilder MapClassOneReadOnlyEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/api/read-only/people",
                async (IClassOneReadOnlyStore store, CancellationToken cancellationToken) =>
                    TypedResults.Ok(await store.GetPeopleAsync(cancellationToken)))
            .WithName("GetClassOnePeople")
            .WithSummary("Get people from the console application's SQLite database")
            .WithDescription("Returns people in alphabetical order. This endpoint does not modify the database.")
            .Produces<IReadOnlyList<PersonResponse>>();

        endpoints.MapGet(
                "/api/read-only/people/{personId:int}/gifts",
                async Task<Results<Ok<PersonGiftsResponse>, NotFound>> (
                    int personId,
                    IClassOneReadOnlyStore store,
                    CancellationToken cancellationToken) =>
                {
                    var person = await store.GetPersonGiftsAsync(personId, cancellationToken);
                    return person is null
                        ? TypedResults.NotFound()
                        : TypedResults.Ok(person);
                })
            .WithName("GetClassOnePersonGifts")
            .WithSummary("Get a person's gifts from the console application's SQLite database")
            .WithDescription("Returns one person and their gifts without allowing changes.")
            .Produces<PersonGiftsResponse>()
            .Produces(StatusCodes.Status404NotFound);

        return endpoints;
    }
}

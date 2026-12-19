using System.Security.Claims;

namespace FairPoint.Api.Common;

public static class EndpointHelpers
{
    // Placeholder for routes from the design that aren't built yet; keeps the full API surface visible in /scalar.
    public static IResult Todo() => Results.Problem(title: "Not implemented yet", statusCode: StatusCodes.Status501NotImplemented);

    public static IResult Problem(int status, string detail) => Results.Problem(detail: detail, statusCode: status);

    public static Guid UserId(this ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
}

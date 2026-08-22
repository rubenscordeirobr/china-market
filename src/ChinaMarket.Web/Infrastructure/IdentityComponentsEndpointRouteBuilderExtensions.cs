using System.Security.Claims;
using ChinaMarket.Core.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace ChinaMarket.Web.Infrastructure;

/// <summary>
/// Endpoints de infraestrutura do Identity — não é API de negócio (única exceção permitida; ver spec 00-05).
/// Versão mínima do 00-04: apenas <c>POST /Account/Logout</c>; o 00-05 completa/reaproveita.
/// </summary>
public static class IdentityComponentsEndpointRouteBuilderExtensions
{
    public static IEndpointConventionBuilder MapAdditionalIdentityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/Account");
        group.MapPost("/Logout", async (ClaimsPrincipal user, SignInManager<AppUser> signIn, [FromForm] string? returnUrl) =>
        {
            await signIn.SignOutAsync();
            return TypedResults.LocalRedirect($"~/{returnUrl ?? string.Empty}");
        });
        return group;
    }
}

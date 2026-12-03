using Auraly.Application.Sales;
using Auraly.Contracts.Sales;
using Auraly.Platform.Application.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using System.Threading.RateLimiting;
using QRCoder;

namespace Auraly.Api;

public static class RestaurantDigitalMenuApi
{
    internal const string OrderSubmissionPolicy = "restaurant-menu-order-submit";
    internal const string OrderQuotePolicy = "restaurant-menu-order-quote";
    private const int CoverMaxBytes = 8 * 1024 * 1024;

    public static void AddRestaurantMenuOrderLimits(this RateLimiterOptions options)
    {
        options.AddFixedWindowLimiter(OrderSubmissionPolicy, limiter =>
        {
            limiter.PermitLimit = 120;
            limiter.Window = TimeSpan.FromMinutes(1);
        });
        options.AddFixedWindowLimiter(OrderQuotePolicy, limiter =>
        {
            limiter.PermitLimit = 240;
            limiter.Window = TimeSpan.FromMinutes(1);
        });
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    }

    public static IEndpointRouteBuilder MapRestaurantDigitalMenuApi(
        this IEndpointRouteBuilder endpoints)
    {
        var admin = endpoints.MapGroup(
            "/api/commerce/v1/restaurant/digital-menu")
            .RequireAuthorization("pos.user");
        admin.MapGet("", async (HttpContext context,
            RestaurantDigitalMenuService service, CancellationToken ct) =>
            await RestaurantAccountApi.Handle(async () =>
            {
                var actor = context.User.ToPartyUserIdentity();
                var config = await service.GetConfigurationAsync(
                    actor.TenantId, actor.BusinessId, actor.Permissions, ct);
                return config is null ? Results.NoContent() : Results.Ok(config);
            }));
        admin.MapPut("", async (HttpContext context,
            RestaurantDigitalMenuService service,
            SaveRestaurantDigitalMenuRequest request, CancellationToken ct) =>
            await RestaurantAccountApi.Handle(async () =>
            {
                var actor = context.User.ToPartyUserIdentity();
                return Results.Ok(await service.SaveConfigurationAsync(
                    actor.TenantId, actor.BusinessId, actor.ActorId,
                    actor.Permissions, request, ct));
            }));
        admin.MapGet("/preview", async (HttpContext context,
            RestaurantDigitalMenuService service, CancellationToken ct) =>
            await RestaurantAccountApi.Handle(async () =>
            {
                var actor = context.User.ToPartyUserIdentity();
                var menu = await service.GetPreviewAsync(actor.TenantId,
                    actor.BusinessId, actor.Permissions, ct);
                return menu is null ? Results.NotFound() : Results.Ok(menu);
            }));
        admin.MapPost("/cover", async (HttpContext context, IFormFile file,
            IBlobStorageService blobs, CancellationToken ct) =>
            await RestaurantAccountApi.Handle(async () =>
            {
                var actor = context.User.ToPartyUserIdentity();
                RestaurantDigitalMenuService.DemandConfiguration(actor.TenantId, actor.BusinessId, actor.Permissions);
                if (file.Length is < 12 or > CoverMaxBytes)
                    throw new RestaurantAccountValidationException("Elige una foto de portada JPG, PNG o WEBP de máximo 8 MB.");
                await using var image = file.OpenReadStream();
                var header = new byte[12];
                await image.ReadExactlyAsync(header, ct);
                image.Position = 0;
                var extension = DetectCoverExtension(header) ?? throw new RestaurantAccountValidationException(
                    "Usa una foto de portada en formato JPG, PNG o WEBP.");
                var reference = await blobs.UploadImageAsync(actor.BusinessId, image,
                    $"{RestaurantDigitalMenuService.CoverDirectory}{Guid.NewGuid():N}{extension}", ct);
                return Results.Ok(new { coverMediaRef = reference });
            })).WithMetadata(new RequestSizeLimitAttribute(CoverMaxBytes + 65_536)).DisableAntiforgery();
        admin.MapGet("/preview/products", async (HttpContext context,
            RestaurantDigitalMenuService service, Guid? categoryId,
            string? search, int? page, CancellationToken ct) =>
            await RestaurantAccountApi.Handle(async () =>
            {
                var actor = context.User.ToPartyUserIdentity();
                var products = await service.GetPreviewProductsAsync(
                    actor.TenantId, actor.BusinessId, actor.Permissions,
                    categoryId, search, page ?? 1, ct);
                return products is null ? Results.NotFound() :
                    Results.Ok(products);
            }));

        var publicMenus = endpoints.MapGroup(
            "/api/public/v1/restaurant-menus").AllowAnonymous();
        publicMenus.MapPost("/{code}/orders/quote", async (
            HttpContext context, RestaurantDigitalMenuService service, string code,
            PublicRestaurantQuoteRequest request, CancellationToken ct) =>
            await RestaurantAccountApi.Handle(async () =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await service.QuoteOrderAsync(code, request, ct));
            }))
            .WithMetadata(new RequestSizeLimitAttribute(32_768))
            .RequireRateLimiting(OrderQuotePolicy);
        publicMenus.MapPost("/{code}/orders", async (
            HttpContext context, RestaurantDigitalMenuService service, string code,
            PublicRestaurantOrderRequest request, CancellationToken ct) =>
            await RestaurantAccountApi.Handle(async () =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var result = await service.CreateOrderAsync(code, request, ct);
                return result.Receipt is { } receipt
                    ? Results.Ok(receipt)
                    : Results.Conflict(result.UpdatedQuote);
            }))
            .WithMetadata(new RequestSizeLimitAttribute(32_768))
            .RequireRateLimiting(OrderSubmissionPolicy);
        publicMenus.MapGet("/{code}", async (
            RestaurantDigitalMenuService service, string code, bool? includeSites,
            CancellationToken ct) =>
            await RestaurantAccountApi.Handle(async () =>
            {
                var menu = await service.GetPublicAsync(code, ct, includeSites == true);
                return menu is null ? Results.NotFound() : Results.Ok(menu);
            }));
        publicMenus.MapGet("/{code}/products", async (
            RestaurantDigitalMenuService service, string code,
            Guid? categoryId, string? search, int? page, CancellationToken ct) =>
            await RestaurantAccountApi.Handle(async () =>
            {
                var products = await service.GetPublicProductsAsync(
                    code, categoryId, search, page ?? 1, ct);
                return products is null ? Results.NotFound() : Results.Ok(products);
            }));
        publicMenus.MapGet("/{code}/qr", async (
            RestaurantDigitalMenuService service, string code,
            string url, CancellationToken ct) =>
            await RestaurantAccountApi.Handle(async () =>
            {
                if (url.Length > 300 || !Uri.TryCreate(url, UriKind.Absolute,
                        out var target) ||
                    target.Scheme is not ("http" or "https") ||
                    !IsMenuQrPath(target.AbsolutePath, code) ||
                    target.Query.Length > 0 || target.Fragment.Length > 0)
                    throw new RestaurantAccountValidationException(
                        "El enlace del QR no es válido.");
                var menu = await service.GetPublicAsync(code, ct);
                if (menu is null) return Results.NotFound();
                using var data = QRCodeGenerator.GenerateQrCode(
                    url, QRCodeGenerator.ECCLevel.Q);
                using var qr = new SvgQRCode(data);
                return Results.Content(qr.GetGraphic(
                    pixelsPerModule: 5,
                    darkColorHex: "#065f55",
                    lightColorHex: "#ffffff",
                    drawQuietZones: true,
                    sizingMode: SvgQRCode.SizingMode.ViewBoxAttribute),
                    "image/svg+xml; charset=utf-8");
            }));
        return endpoints;
    }

    private static bool IsMenuQrPath(string path, string code) =>
        code.Length == 32 && code.All(Uri.IsHexDigit) &&
        path == $"/m/{WebEncoders.Base64UrlEncode(Convert.FromHexString(code))}";

    private static string? DetectCoverExtension(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return ".jpg";
        if (header.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return ".png";
        return header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8) ? ".webp" : null;
    }
}

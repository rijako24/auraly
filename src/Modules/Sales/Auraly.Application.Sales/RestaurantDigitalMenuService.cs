using Auraly.Contracts.Sales;

namespace Auraly.Application.Sales;

public interface IRestaurantDigitalMenuStore
{
    Task<RestaurantDigitalMenuConfiguration?> GetConfigurationAsync(
        Guid tenantId, Guid businessId, CancellationToken ct);
    Task<RestaurantDigitalMenuConfiguration> SaveConfigurationAsync(
        Guid tenantId, Guid businessId, Guid userId,
        SaveRestaurantDigitalMenuRequest request, CancellationToken ct);
    Task<RestaurantDigitalMenuView?> GetPublicAsync(
        string publicCode, CancellationToken ct, bool includeSites = false);
    Task<RestaurantDigitalMenuProductPage?> GetPublicProductsAsync(
        string publicCode, Guid? categoryId, string? search, int page, CancellationToken ct);
    Task<RestaurantDigitalMenuView?> GetPreviewAsync(
        Guid tenantId, Guid businessId, CancellationToken ct);
    Task<RestaurantDigitalMenuProductPage?> GetPreviewProductsAsync(
        Guid tenantId, Guid businessId, Guid? categoryId, string? search, int page,
        CancellationToken ct);
    Task<PublicRestaurantQuote> QuoteOrderAsync(
        string publicCode, PublicRestaurantQuoteRequest request, CancellationToken ct);
    Task<PublicRestaurantOrderResult> CreateOrderAsync(
        string publicCode, PublicRestaurantOrderRequest request, CancellationToken ct);
}

public sealed class RestaurantDigitalMenuService(IRestaurantDigitalMenuStore store)
{
    public const string CoverDirectory = "restaurant-menu-cover/";
    public Task<RestaurantDigitalMenuConfiguration?> GetConfigurationAsync(
        Guid tenantId, Guid businessId, IReadOnlySet<string> permissions,
        CancellationToken ct)
    {
        DemandConfiguration(tenantId, businessId, permissions);
        return store.GetConfigurationAsync(tenantId, businessId, ct);
    }

    public Task<RestaurantDigitalMenuConfiguration> SaveConfigurationAsync(
        Guid tenantId, Guid businessId, Guid userId,
        IReadOnlySet<string> permissions,
        SaveRestaurantDigitalMenuRequest request, CancellationToken ct)
    {
        DemandConfiguration(tenantId, businessId, permissions);
        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(request.Title) ||
            request.Title.Trim().Length > 100 ||
            request.Introduction?.Trim().Length > 500)
            throw new RestaurantAccountValidationException(
                "El nombre o la descripción del menú no son válidos.");
        if (request.Products is { } selected &&
            (selected.Count > 500 || selected.Any(item =>
                item is null || item.ProductId == Guid.Empty ||
                item.PublicDescription?.Trim().Length > 400) ||
             selected.Select(item => item.ProductId).Distinct().Count() != selected.Count))
            throw new RestaurantAccountValidationException(
                "La selección de productos del menú no es válida.");
        if (request.IsPublished && request.Products is { Count: 0 })
            throw new RestaurantAccountValidationException(
                "Selecciona los productos de la carta antes de publicarla.");
        if (request.SiteBusinessIds is { } sites && (sites.Count is < 1 or > 50 ||
            !sites.Contains(businessId) || sites.Contains(Guid.Empty) || sites.Distinct().Count() != sites.Count))
            throw new RestaurantAccountValidationException("Revisa las sedes seleccionadas para esta carta.");
        if (request.CoverMediaRef is { } cover &&
            (request.ClearCover || !cover.StartsWith(CoverDirectory, StringComparison.Ordinal) ||
             Path.GetExtension(cover) is not (".jpg" or ".png" or ".webp") ||
             !Guid.TryParseExact(Path.GetFileNameWithoutExtension(cover), "N", out _) ||
             cover != CoverDirectory + Path.GetFileName(cover)))
            throw new RestaurantAccountValidationException("Selecciona una foto de portada válida.");
        return store.SaveConfigurationAsync(tenantId, businessId, userId,
            request with { Title = request.Title.Trim(),
                Introduction = string.IsNullOrWhiteSpace(request.Introduction)
                    ? null : request.Introduction.Trim(),
                Products = request.Products?.Select(item => item with {
                    PublicDescription = string.IsNullOrWhiteSpace(item.PublicDescription)
                        ? null : item.PublicDescription.Trim(),
                    OptionGroups = NormalizeOptionGroups(item.ProductId, item.OptionGroups)
                }).ToArray() }, ct);
    }

    private static RestaurantMenuOptionGroup[]? NormalizeOptionGroups(Guid productId,
        IReadOnlyList<RestaurantMenuOptionGroup>? groups)
    {
        if (groups is null) return null;
        if (groups.Count > 5 || groups.Any(group => group is null || group.GroupId == Guid.Empty ||
            string.IsNullOrWhiteSpace(group.Name) || group.Name.Trim().Length > 80 ||
            group.ProductIds is null || group.ProductIds.Count is < 1 or > 20 ||
            group.Minimum < 0 || group.Maximum < Math.Max(group.Minimum, 1) || group.Maximum > group.ProductIds.Count ||
            group.ProductIds.Any(id => id == Guid.Empty || id == productId) ||
            group.ProductIds.Distinct().Count() != group.ProductIds.Count) ||
            groups.Select(group => group.GroupId).Distinct().Count() != groups.Count)
            throw new RestaurantAccountValidationException("Revisa el nombre, los productos y la cantidad permitida en cada grupo de adicionales.");
        return groups.Select(group => group with { Name = group.Name.Trim() }).ToArray();
    }

    public Task<RestaurantDigitalMenuView?> GetPublicAsync(
        string publicCode, CancellationToken ct, bool includeSites = false) =>
        store.GetPublicAsync(ValidateCode(publicCode), ct, includeSites);

    public Task<RestaurantDigitalMenuProductPage?> GetPublicProductsAsync(
        string publicCode, Guid? categoryId, string? search, int page, CancellationToken ct)
    {
        search = ValidateProductPage(categoryId, search, page);
        return store.GetPublicProductsAsync(ValidateCode(publicCode),
            categoryId, search, page, ct);
    }

    public Task<PublicRestaurantQuote> QuoteOrderAsync(
        string publicCode, PublicRestaurantQuoteRequest request, CancellationToken ct) =>
        store.QuoteOrderAsync(ValidateCode(publicCode),
            request with { Lines = ValidateOrderLines(request.Mode, request.Lines) }, ct);

    public Task<PublicRestaurantOrderResult> CreateOrderAsync(
        string publicCode, PublicRestaurantOrderRequest request, CancellationToken ct)
    {
        var lines = ValidateOrderLines(request.Mode, request.Lines);
        var name = request.Name?.Trim();
        var phone = request.Phone?.Trim();
        var address = request.Address?.Trim();
        if (request.IdempotencyKey == Guid.Empty || request.QuoteVersion is not { Length: 64 } ||
            !request.QuoteVersion.All(char.IsAsciiHexDigit))
            throw new RestaurantAccountValidationException("Revisa el total antes de registrar el pedido.");
        if (string.IsNullOrEmpty(name) || name.Length > 150 ||
            phone is null || phone.Length > 30 || phone.Count(char.IsAsciiDigit) is < 7 or > 15 ||
            phone.Any(character => !char.IsAsciiDigit(character) && character is not ('+' or ' ' or '-' or '(' or ')')))
            throw new RestaurantAccountValidationException("Indica un nombre y teléfono de contacto válidos.");
        if (request.Mode == RestaurantOrderMode.Delivery &&
            (string.IsNullOrEmpty(address) || address.Length > 500))
            throw new RestaurantAccountValidationException("Indica la dirección de entrega del pedido.");
        return store.CreateOrderAsync(ValidateCode(publicCode),
            request with { Lines = lines, Name = name, Phone = phone, QuoteVersion = request.QuoteVersion.ToUpperInvariant(),
                Address = request.Mode == RestaurantOrderMode.Delivery ? address : null }, ct);
    }

    private static PublicRestaurantOrderLine[] ValidateOrderLines(
        RestaurantOrderMode mode, IReadOnlyList<PublicRestaurantOrderLine>? lines)
    {
        if (mode is not (RestaurantOrderMode.Pickup or RestaurantOrderMode.Delivery) ||
            lines is null || lines.Count is < 1 or > 40 ||
            lines.Any(line => line is null || line.ProductId == Guid.Empty ||
                line.Quantity is <= 0 or > 50 || decimal.Round(line.Quantity, 3) != line.Quantity ||
                line.Note?.Trim().Length > 250 || line.Options is { Count: > 20 } ||
                (line.Options?.Any(option => option is null || option.GroupId == Guid.Empty || option.ProductId == Guid.Empty ||
                    option.Quantity is < 1 or > 50) ?? false) ||
                (line.Options is { } options && options.DistinctBy(option => (option.GroupId, option.ProductId)).Count() != options.Count)) ||
            lines.Sum(line => line.Quantity) > 200)
            throw new RestaurantAccountValidationException("Revisa la modalidad, las cantidades y las indicaciones del pedido.");
        return lines.Select(line => line with {
            Note = string.IsNullOrWhiteSpace(line.Note) ? null : line.Note.Trim(),
            // El valor unitario implícito conserva el hash de los pedidos registrados con el contrato anterior.
            Options = line.Options is { Count: > 0 } ? line.Options.Select(option => option.Quantity == 1
                ? option with { Quantity = null } : option).OrderBy(option => option.GroupId)
                .ThenBy(option => option.ProductId).ToArray() : null
        }).ToArray();
    }

    public Task<RestaurantDigitalMenuView?> GetPreviewAsync(
        Guid tenantId, Guid businessId, IReadOnlySet<string> permissions,
        CancellationToken ct)
    {
        DemandConfiguration(tenantId, businessId, permissions);
        return store.GetPreviewAsync(tenantId, businessId, ct);
    }

    public Task<RestaurantDigitalMenuProductPage?> GetPreviewProductsAsync(
        Guid tenantId, Guid businessId, IReadOnlySet<string> permissions,
        Guid? categoryId, string? search, int page, CancellationToken ct)
    {
        DemandConfiguration(tenantId, businessId, permissions);
        search = ValidateProductPage(categoryId, search, page);
        return store.GetPreviewProductsAsync(tenantId, businessId,
            categoryId, search, page, ct);
    }

    private static string? ValidateProductPage(Guid? categoryId, string? search, int page)
    {
        if (categoryId == Guid.Empty || page is < 1 or > 1000)
            throw new RestaurantAccountValidationException("La categoría o página no es válida.");
        search = search?.Trim();
        if (search?.Length > 120)
            throw new RestaurantAccountValidationException("La búsqueda admite hasta 120 caracteres.");
        return string.IsNullOrEmpty(search) ? null : search;
    }

    private static string ValidateCode(string? code)
    {
        if (code is null || code.Length != 32 ||
            !code.All(character => char.IsAsciiHexDigit(character)))
            throw new RestaurantAccountValidationException(
                "El enlace del menú no es válido.");
        return code.ToLowerInvariant();
    }

    public static void DemandConfiguration(Guid tenantId, Guid businessId,
        IReadOnlySet<string> permissions)
    {
        if (tenantId == Guid.Empty || businessId == Guid.Empty ||
            !permissions.Contains("businesses.update"))
            throw new RestaurantAccountForbiddenException(
                "No tienes permiso para configurar el menú digital.");
    }
}

using Auraly.Pos.Printing;
using Xunit;

namespace Auraly.Desktop.Tests;

public sealed class ThermalClosurePrintingTests
{
    [Theory]
    [InlineData(80, 203, 283.2512, 512)]
    [InlineData(80, 203, 250, 504)]
    [InlineData(80, 0, 0, 512)]
    [InlineData(58, 203, 228, 384)]
    public void Direct_closure_fits_the_printable_thermal_width(
        int paperMillimeters, int dpi, double driverWidth, int expectedDots)
    {
        var dots = AuralyRenderedPrintForm.ThermalRasterWidth(
            paperMillimeters, dpi, driverWidth, PosPrintTemplateCatalog.WorkSessionClosure.Code);

        Assert.Equal(expectedDots, dots);
    }

    [Fact]
    public void Direct_restaurant_closure_uses_the_same_width()
    {
        var dots = AuralyRenderedPrintForm.ThermalRasterWidth(
            80, 203, 283.2512, PosPrintTemplateCatalog.RestaurantWorkSessionClosure.Code);

        Assert.Equal(512, dots);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Direct_electronic_invoice_keeps_its_right_column_inside_the_printable_width(bool restaurant)
    {
        var template = PosPrintTemplateCatalog.SalesInvoice;
        if (restaurant) template = PosPrintTemplateCatalog.ForRestaurantSale(template);

        Assert.Equal(512, AuralyRenderedPrintForm.ThermalRasterWidth(80, 203, 283.2512, template.Code));
    }

    [Theory]
    [InlineData("sales-receipt")]
    [InlineData(null)]
    public void Other_receipts_keep_the_driver_width(string? reportCode)
    {
        Assert.Equal(568, AuralyRenderedPrintForm.ThermalRasterWidth(80, 203, 283.2512, reportCode));
    }
}

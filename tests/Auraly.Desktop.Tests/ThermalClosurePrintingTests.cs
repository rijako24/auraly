using Auraly.Pos.Printing;
using System.Drawing;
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
    [InlineData(3, 101, 479, 4)]
    [InlineData(3, 101, 403.9, 3)]
    [InlineData(2, 101, 350, 2)]
    [InlineData(4, 73, 479, 4)]
    public void Dense_invoice_qr_uses_four_solid_dots_when_the_full_symbol_fits(
        int preferred, int modules, double availableDots, int expected)
    {
        Assert.Equal(expected, AuralyRenderedPrintForm.ElectronicInvoiceQrPixelsPerModule(preferred, modules, availableDots));
    }

    [Theory]
    [InlineData(true, 255)]
    [InlineData(false, 0)]
    public void Direct_electronic_invoice_excludes_light_text_edges_from_the_black_raster(
        bool directElectronicInvoice, int grayOutput)
    {
        using var image = new Bitmap(8, 1);
        using (var graphics = Graphics.FromImage(image))
            graphics.Clear(Color.White);
        image.SetPixel(0, 0, Color.Black);
        image.SetPixel(1, 0, Color.FromArgb(170, 170, 170));

        using var output = AuralyRenderedPrintForm.ToThermalMonochrome(image, 8, null, directElectronicInvoice);

        Assert.Equal(0, output.GetPixel(0, 0).R);
        Assert.Equal(grayOutput, output.GetPixel(1, 0).R);
        Assert.Equal(255, output.GetPixel(2, 0).R);
    }

    [Theory]
    [InlineData("sales-receipt")]
    [InlineData(null)]
    public void Other_receipts_keep_the_driver_width(string? reportCode)
    {
        Assert.Equal(568, AuralyRenderedPrintForm.ThermalRasterWidth(80, 203, 283.2512, reportCode));
    }
}

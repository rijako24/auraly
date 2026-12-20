using Auraly.Commerce.Accounting.Domain;

namespace Auraly.Foundation.Tests;

public sealed class PucAuxiliaryDefinitionTests
{
    [Theory]
    [InlineData("General", "Expense", "Debit", false, false, null)]
    [InlineData("Receivable", "Asset", "Debit", true, false, null)]
    [InlineData("Payable", "Liability", "Credit", true, false, null)]
    [InlineData("SupplierAdvance", "Asset", "Debit", true, false, null)]
    [InlineData("CustomerAdvance", "Liability", "Credit", true, false, null)]
    [InlineData("Cash", "Asset", "Debit", false, false, "Cash")]
    [InlineData("Bank", "Asset", "Debit", false, true, "Transfer")]
    [InlineData("CardClearing", "Asset", "Debit", false, false, "DebitCard")]
    [InlineData("CreditCardLiability", "Liability", "Credit", false, true, "CreditCard")]
    [InlineData("UnallocatedPurchaseCost", "Asset", "Debit", false, false, null)]
    public void The_function_validates_its_dimensions_independently_of_a_posting_mapping(
        string function, string type, string balance, bool party, bool bank, string? method)
    {
        Assert.Null(PucAuxiliaryDefinition.Validate(function, type, balance, true, party, bank, method));
        if (function == "General") return;
        Assert.NotNull(PucAuxiliaryDefinition.Validate(function, type, balance, false, party, bank, method));
        var oppositeBalance = balance == "Debit" ? "Credit" : "Debit";
        Assert.NotNull(PucAuxiliaryDefinition.Validate(function, type, oppositeBalance, true, party, bank, method));
        if (party) Assert.NotNull(PucAuxiliaryDefinition.Validate(function, type, balance, true, false, bank, method));
    }

    [Fact]
    public void Bank_auxiliary_can_take_its_bank_from_the_transfer_form_while_credit_card_liability_requires_its_issuer()
    {
        Assert.Null(PucAuxiliaryDefinition.Validate("Bank","Asset","Debit",true,false,false,"Transfer"));
        Assert.NotNull(PucAuxiliaryDefinition.Validate("CreditCardLiability","Liability","Credit",true,false,false,"CreditCard"));
    }
    [Theory]
    [InlineData("Asset", "Debit", true, false, null, true)]
    [InlineData("Liability", "Debit", true, false, null, false)]
    [InlineData("Asset", "Credit", true, false, null, false)]
    [InlineData("Asset", "Debit", false, false, null, false)]
    [InlineData("Asset", "Debit", true, true, null, false)]
    [InlineData("Asset", "Debit", true, false, "Cash", false)]
    public void Unallocated_purchase_cost_is_an_explicit_asset_without_treasury_dimensions(
        string type, string side, bool posting, bool bank, string? payment, bool valid)
    {
        var error = PucAuxiliaryDefinition.Validate("UnallocatedPurchaseCost", type, side, posting, false, bank, payment);
        if (valid) Assert.Null(error);
        else Assert.NotNull(error);
    }
}

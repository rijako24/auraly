using Auraly.Domain.WorkSessions;

namespace Auraly.Foundation.Tests;

public sealed class CashMovementTests
{
    [Theory]
    [InlineData(CashMovementDirection.In, 25000)]
    [InlineData(CashMovementDirection.Out, -25000)]
    public void Movement_has_the_expected_drawer_sign(CashMovementDirection direction, decimal signed)
    {
        var businessId = Guid.NewGuid();
        var reason = CashMovementReasonDefinition.Create(Guid.NewGuid(), businessId, "reason",
            "Movimiento", direction, "OtherIncome", false, true);
        var movement = CashMovement.Create(Guid.NewGuid(), businessId, Guid.NewGuid(), reason,
            25_000m, DateTimeOffset.UtcNow, "REF-001", "Nota", Guid.NewGuid());

        Assert.Equal(signed, movement.SignedAmount);
        Assert.Equal("REASON", movement.Reason.Code);
    }

    [Fact]
    public void Reference_is_optional_and_business_scope_is_enforced()
    {
        var businessId = Guid.NewGuid();
        var reason = CashMovementReasonDefinition.Create(Guid.NewGuid(), businessId, "bank",
            "Consignacion", CashMovementDirection.Out, "Bank", true, true);

        var movement = CashMovement.Create(
            Guid.NewGuid(), businessId, Guid.NewGuid(), reason, 1m, DateTimeOffset.UtcNow,
            null, null, Guid.NewGuid());
        Assert.Null(movement.Reference);
        Assert.Throws<CashMovementRuleException>(() => CashMovement.Create(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), reason, 1m, DateTimeOffset.UtcNow,
            "REF", null, null));
    }
}

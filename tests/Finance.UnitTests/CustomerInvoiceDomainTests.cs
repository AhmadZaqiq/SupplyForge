using SupplyForge.Finance.Domain;

namespace SupplyForge.Finance.UnitTests;

/// <summary>
/// Domain tests for CustomerInvoice (FIN-020 INC1: FIN-020/FIN-021/FIN-022).
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class CustomerInvoiceDomainTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(CustomerInvoiceStatus.Issued, -1, true)]
    [InlineData(CustomerInvoiceStatus.Issued, 1, false)]
    [InlineData(CustomerInvoiceStatus.Issued, 0, false)]
    [InlineData(CustomerInvoiceStatus.PartiallyPaid, -1, true)]
    [InlineData(CustomerInvoiceStatus.PartiallyPaid, 1, false)]
    [InlineData(CustomerInvoiceStatus.Draft, -1, false)]
    [InlineData(CustomerInvoiceStatus.Paid, -1, false)]
    [InlineData(CustomerInvoiceStatus.Void, -1, false)]
    public void FIN_022_IsOverdue_DerivedFromDueDateAndStatus(
        CustomerInvoiceStatus status, int dueOffsetDays, bool expected)
    {
        var invoice = new CustomerInvoice
        {
            Status = status,
            DueDate = AsOf.AddDays(dueOffsetDays),
        };

        Assert.Equal(expected, invoice.IsOverdue(AsOf));
    }

    [Fact]
    public void FIN_022_IsOverdue_NullDueDate_NeverOverdue()
    {
        var invoice = new CustomerInvoice
        {
            Status = CustomerInvoiceStatus.Issued,
            DueDate = null,
        };

        Assert.False(invoice.IsOverdue(AsOf));
    }

    [Fact]
    public void FIN_022_StatusEnum_DoesNotStoreOverdue()
    {
        Assert.DoesNotContain("Overdue", Enum.GetNames<CustomerInvoiceStatus>());
    }
}

using SupplyForge.Finance.Domain;

namespace SupplyForge.Finance.UnitTests;

/// <summary>
/// Domain tests for FIN-025 INC1: CustomerCreditNote defaults and the
/// worked examples from `docs/OWNER-BRIEF-2.md` (bill 1000 / paid 600 /
/// credit 200; fully paid case) computed through the domain coverage
/// helpers the INC2 service will use. Requirement IDs in every test name
/// (NFR-051).
/// </summary>
public sealed class CustomerCreditNoteDomainTests
{
    private static CustomerInvoice Invoice(decimal total, CustomerInvoiceStatus status) => new()
    {
        Id = Guid.NewGuid(),
        InvoiceNumber = "INV-TEST-1",
        DispatchId = Guid.NewGuid(),
        SalesOrderId = Guid.NewGuid(),
        BranchId = Guid.NewGuid(),
        CustomerId = Guid.NewGuid(),
        InvoiceDate = DateTimeOffset.UtcNow,
        DueDate = DateTimeOffset.UtcNow.AddDays(30),
        Subtotal = total,
        TotalAmount = total,
        Status = status,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        RowVersion = new byte[8],
    };

    [Fact]
    public void FIN_025_CreditNote_DefaultsToDraft()
    {
        var note = new CustomerCreditNote();

        Assert.Equal(CustomerCreditNoteStatus.Draft, note.Status);
        Assert.Equal(Guid.Empty, note.CustomerInvoiceId);
        Assert.Equal(0m, note.Amount);
    }

    [Fact]
    public void FIN_025_OpenBalance_WorkedExample_PartialPaid600Credit200_OpenBalance200()
    {
        // Brief Example A: bill 1000, paid 600, credit note 200 → still owed 200.
        var invoice = Invoice(1000m, CustomerInvoiceStatus.PartiallyPaid);

        Assert.Equal(200m, invoice.OpenBalance(600m, 200m));
    }

    [Fact]
    public void FIN_025_StatusAfterCoverage_BalancePositive_StaysPartiallyPaid()
    {
        // Brief Option A (decision 2): a credit note alone never changes the
        // label while a balance remains.
        var invoice = Invoice(1000m, CustomerInvoiceStatus.PartiallyPaid);

        Assert.Equal(CustomerInvoiceStatus.PartiallyPaid,
            invoice.StatusAfterCoverage(600m, 200m));
    }

    [Fact]
    public void FIN_025_StatusAfterCoverage_PaymentsPlusCreditsCoverTotal_BecomesPaid()
    {
        // Owner amendment (2026-12-15): payments + credit notes covering the
        // total (open balance 0) → Paid; balance 0 never shows PartiallyPaid.
        var invoice = Invoice(1000m, CustomerInvoiceStatus.PartiallyPaid);

        Assert.Equal(CustomerInvoiceStatus.Paid,
            invoice.StatusAfterCoverage(600m, 400m));
    }

    [Fact]
    public void FIN_025_StatusAfterCoverage_FullCreditOnIssued_BecomesPaid()
    {
        var invoice = Invoice(1000m, CustomerInvoiceStatus.Issued);

        Assert.Equal(CustomerInvoiceStatus.Paid,
            invoice.StatusAfterCoverage(0m, 1000m));
    }

    [Fact]
    public void FIN_025_OpenBalance_FullyPaidCase_Credit200_GoesNegativeAsCustomerCredit()
    {
        // Brief Example B: bill 1000 fully paid (1000 allocated), then a 200
        // credit note → raw balance −200 (customer credit; INC2 validates
        // caps, status stays Paid and never moves backward).
        var invoice = Invoice(1000m, CustomerInvoiceStatus.Paid);

        Assert.Equal(-200m, invoice.OpenBalance(1000m, 200m));
        Assert.Equal(CustomerInvoiceStatus.Paid,
            invoice.StatusAfterCoverage(1000m, 200m));
    }

    [Fact]
    public void FIN_025_StatusAfterCoverage_DraftAndVoid_NeverMove()
    {
        Assert.Equal(CustomerInvoiceStatus.Draft,
            Invoice(100m, CustomerInvoiceStatus.Draft).StatusAfterCoverage(100m, 0m));
        Assert.Equal(CustomerInvoiceStatus.Void,
            Invoice(100m, CustomerInvoiceStatus.Void).StatusAfterCoverage(0m, 100m));
    }
}

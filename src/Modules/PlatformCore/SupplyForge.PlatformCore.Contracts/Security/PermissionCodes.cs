namespace SupplyForge.PlatformCore.Contracts.Security;

/// <summary>
/// PLT-020 permission catalogue codes referenced by Host <c>perm:*</c> policies
/// and by the platform catalogue seed (A0-3 Step 3). Single source of truth so
/// a policy name can never drift from the catalogue row it resolves against.
/// Codes are lowercase and stable: the unique Permission.Code index sits on a
/// case-insensitive collation, so a case variant would collide with (or
/// silently resolve to) the canonical row. Module codes join with their
/// module permission matrix (PRD §6.4.1), never before.
/// </summary>
public static class PermissionCodes
{
    public const string PlatformNotificationRead = "platform.notification.read";
    /// <summary>AUDIT-READ-1 inc. 3: branch-scoped audit search (PLT-041/PLT-045).</summary>
    public const string PlatformAuditRead = "platform.audit.read";
    public const string PlatformNotificationRaise = "platform.notification.raise";
    public const string PlatformApiKeyManage = "platform.apikey.manage";
    public const string PlatformUserManage = "platform.user.manage";

    // A2-2 B1: Approval engine permission (PLT-030, PLT-034)
    public const string ApprovalApprove = "perm:approval.approve";

    // B1: Finance invoice permissions (FIN-029a, FIN-038)
    public const string FinanceInvoiceSkip = "finance.invoice.skip";
    public const string FinanceInvoiceGenerate = "finance.invoice.generate";

    // B2: Finance invoice lifecycle permissions (FIN-004, FIN-005)
    public const string FinanceInvoiceApprove = "finance.invoice.approve";
    public const string FinanceInvoiceDispute = "finance.invoice.dispute";
    public const string FinanceInvoiceCancel = "finance.invoice.cancel";

    // B2: Finance payment permissions (FIN-004 → FIN-010+)
    public const string FinancePaymentRecord = "finance.payment.record";
    public const string FinancePaymentAllocate = "finance.payment.allocate";
    public const string FinancePaymentCrossBranch = "finance.payment.cross_branch";

    // B2: Finance credit/debit note permissions (FIN-007)
    public const string FinanceCreditNoteCreate = "finance.creditnote.create";
    public const string FinanceCreditNoteApply = "finance.creditnote.apply";
    public const string FinanceCreditNoteVoid = "finance.creditnote.void";

    // FIN-HTTP (B-12 Option B, 2026-12-15): AR read doors. New codes — no
    // invoice/credit-note read code existed; seeded CompanyAdministrator-only
    // by Host FinanceArSeed (agent default recorded in Decision Register).
    public const string FinanceCustomerInvoiceRead = "finance.customerinvoice.read";
    public const string FinanceCustomerCreditNoteRead = "finance.customercreditnote.read";
}

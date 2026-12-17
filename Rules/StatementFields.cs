using System.Text.RegularExpressions;
using IvyPdf;
using IvyPdf.Layout;

namespace StatementPipeline.Rules;

/// <summary>A field's value and where it was read from.</summary>
/// <param name="Value">The amount in full units (dollars, not thousands or millions), or null when the filing does not
/// report this account.</param>
/// <param name="Page">The page it was read from (0 when not found).</param>
/// <param name="Source">The text it was read from, for a reviewer: e.g. "Total assets | March 28, 2026 | $ 371,082".</param>
/// <param name="Evidence">The value with where it is on the page: the cell, its row label and its column header (page, box, tokens).</param>
public sealed record Field(decimal? Value, int Page, string Source, Sourced<decimal>? Evidence = null)
{
    public static Field NotReported(string why) => new(null, 0, why);

    /// <summary>A <see cref="Found"/> (<c>dt.Lookup(...)</c>) as a field: its value in full units (<c>Scaled</c>) with page and
    /// source, or "not reported" with the reason it gives. Flip the sign or take the absolute value yourself where the template says.</summary>
    public static Field From(Found f) => f.Ok && f.Scaled != null ? new(f.Scaled, f.Page, f.Source, f.AsSourced()) : NotReported(f.Why ?? "not found");
}

/// <summary>
/// The template: standard accounts of a 10-Q / 10-K, for the filing's own period - the balance sheet at the period end
/// (the most recent date column), the cash-flow statement for the period it reports (year to date in a 10-Q).
/// One public static method per field, taking the parser and returning a <see cref="Field"/>.
///
/// Conventions: amounts in full units (apply the statement's "in thousands"/"in millions"); cash flows signed as the
/// statement presents them (an outflow, printed in brackets, is negative); CapitalExpenditures is the amount paid, positive;
/// a net loss is negative. Return <see cref="Field.NotReported"/> when the filing does not have the account (banks have no
/// current assets) - never a guess.
///
/// Every field is a ladder: wordings from the most exact to the loosest (labels are tested lower-case); the first rung that
/// finds a value wins, and two rows with different values stop the ladder as "ambiguous" rather than guess.
/// </summary>
public static class StatementFields
{
    /// <summary>Change it when a rule changes: results are stored with it, and a run skips documents already done with the same version.</summary>
    public const string Version = "statements-1";

    // ---- balance sheet ------------------------------------------------------------------------------------------------

    /// <summary>Cash and cash equivalents (balance sheet).</summary>
    public static Field CashAndCashEquivalents(PdfParser p)
    {
        var plain = new Regex(@"^cash( and (cash )?equivalents)?(, at carrying value)?$");
        var total = new Regex(@"^total cash and (cash )?equivalents$");      // banks: "Cash and due from banks" + "Short-term investments"
        var bs = p.Reset().BalanceSheet();
        return Field.From(bs.Lookup(plain, column: "Current").Or(() => bs.Lookup(total, column: "Current")));
    }

    /// <summary>Total current assets.</summary>
    public static Field TotalCurrentAssets(PdfParser p)
    {
        var labels = new[] { "Total current assets" };
        return Field.From(p.Reset().BalanceSheet().WithoutSubEntityBlocks().Lookup(labels, column: "Current"));
    }

    /// <summary>Total assets.</summary>
    public static Field TotalAssets(PdfParser p)
    {
        var labels = new[] { "Total assets" };
        return Field.From(p.Reset().BalanceSheet().Lookup(labels, column: "Current"));
    }

    /// <summary>Inventories (net).</summary>
    public static Field Inventory(PdfParser p)
    {
        var plain = new Regex(@"^(total )?(merchandise )?inventor(y|ies)(,? net| \(net\)| - net)?$");
        var anyInventory = new Regex(@"^[^,]*inventor(y|ies)\b");             // "Supplies inventories", "Inventories of materials and supplies, net"
        var bs = p.Reset().BalanceSheet();
        return Field.From(bs.Lookup(plain, column: "Current").Or(() => bs.Lookup(anyInventory, column: "Current")));
    }

    /// <summary>Total current liabilities.</summary>
    public static Field TotalCurrentLiabilities(PdfParser p)
    {
        var labels = new[] { "Total current liabilities" };
        return Field.From(p.Reset().BalanceSheet().WithoutSubEntityBlocks().Lookup(labels, column: "Current"));
    }

    /// <summary>Total liabilities.</summary>
    public static Field TotalLiabilities(PdfParser p)
    {
        var labels = new[] { "Total liabilities" };
        return Field.From(p.Reset().BalanceSheet().Lookup(labels, column: "Current"));
    }

    /// <summary>Retained earnings (accumulated deficit) - negative when a deficit.</summary>
    public static Field RetainedEarnings(PdfParser p)
    {
        // REITs call it "distributions in excess of earnings"
        var labels = new Regex(@"^((retained|accumulated|reinvested) (earnings|deficit)|(cumulative )?distributions in excess of .*(earnings|income))( \(.*\))?$");
        return Field.From(p.Reset().BalanceSheet().Lookup(labels, column: "Current"));
    }

    /// <summary>Total stockholders' (shareholders') equity.</summary>
    public static Field TotalEquity(PdfParser p)
    {
        var parentTotal = new Regex(@"^total (?!liabilities).*(stock|share)holders['’]? ?(equity|deficit|deficiency)");
        var parentOnly = new Regex(@"^[^,]*(stock|share)holders['’]? equity$");         // "HNI Corporation shareholders' equity" above the non-controlling interest
        var withMinority = new Regex(@"^total (equity|deficit|capital|net assets|partners['’]? (capital|equity|deficit))$");
        var bs = p.Reset().BalanceSheet();
        return Field.From(bs.Lookup(parentTotal, column: "Current")
            .Or(() => bs.Lookup(parentOnly, column: "Current"))
            .Or(() => bs.Lookup(withMinority, column: "Current")));
    }

    /// <summary>Total liabilities and stockholders' equity.</summary>
    public static Field TotalLiabilitiesAndEquity(PdfParser p)
    {
        var labels = new Regex(@"^total (liabilities|capitalization)\b.*(equity|deficit|capital|liabilities)");
        return Field.From(p.Reset().BalanceSheet().RowsEqualToTotalAssets(labels).Lookup(labels, column: "Current"));
    }

    // ---- cash-flow statement --------------------------------------------------------------------------------------------

    /// <summary>Net income (loss) - the first line of the operating section of the cash-flow statement.</summary>
    public static Field NetIncome(PdfParser p)
    {
        var labels = new Regex(@"^net (income|earnings|loss|\(loss\)|profit)");
        var incomeStatement = new Regex(@"^net (income|earnings|loss|\(loss\) income|income \(loss\)|earnings \(loss\)|\(loss\) earnings)$");     // when the cash flow starts at "income from continuing operations"
        return Field.From(p.Reset().CashFlowStatement().Lookup(labels, section: "operating", column: "Current")
            .Or(() => p.Reset().IncomeStatement().Lookup(incomeStatement, column: "Current")));
    }

    /// <summary>Depreciation and amortization (cash-flow statement, adjustments to net income).</summary>
    public static Field DepreciationAndAmortization(PdfParser p)
    {
        var both = new[] { "Depreciation and amortization", "Depreciation, depletion and amortization", "Depreciation, amortization and accretion" };
        var anyDepreciation = new Regex(@"^(amortization and )?depreciation");
        var cf = p.Reset().CashFlowStatement();
        return Field.From(cf.Lookup(both, section: "operating", column: "Current")
            .Or(() => cf.Lookup(anyDepreciation, section: "operating", column: "Current")));
    }

    /// <summary>Net cash provided by (used in) operating activities.</summary>
    public static Field NetCashFromOperatingActivities(PdfParser p)
        => NetCash(p, "operating");

    /// <summary>Net cash provided by (used in) investing activities.</summary>
    public static Field NetCashFromInvestingActivities(PdfParser p)
        => NetCash(p, "investing");

    /// <summary>Net cash provided by (used in) financing activities.</summary>
    public static Field NetCashFromFinancingActivities(PdfParser p)
        => NetCash(p, "financing");

    /// <summary>Capital expenditures: payments for property, plant and equipment - positive.</summary>
    public static Field CapitalExpenditures(PdfParser p)
    {
        var labels = new Regex(@"^(capital expenditures|capital additions|(purchases?|acquisitions?|additions?|payments?|expenditures?) (of|for|to)( acquire)? .*(propert(y|ies)|premises|plant|fixed assets))");
        var paid = Field.From(p.Reset().CashFlowStatement().Lookup(labels, section: "investing", column: "Current"));
        return paid with { Value = paid.Value == null ? null : Math.Abs(paid.Value.Value) };
    }

    // the one total of a section: "Net cash provided by operating activities" (not its "continuing operations" part), else
    // the unnamed "Net cash provided (used)", else the continuing-operations total
    private static Field NetCash(PdfParser p, string activity)
    {
        const string total = @"^(net cash|cash(?! flows? (from|provided|used|related)))\b";   // not the heading "Cash flows from ..."
        var named = new Regex(total + @".*\b" + activity + @" activities$");
        var unnamed = new Regex(@"^net cash( provided| used| flows?)?( by| in| from)?( ?\(.*\))?$");
        var continuing = new Regex(total + @".*\b" + activity + @" activities.*continuing operations");
        var cf = p.Reset().CashFlowStatement();
        return Field.From(cf.Lookup(named, section: activity, column: "Current")
            .Or(() => cf.Lookup(unnamed, section: activity, column: "Current"))
            .Or(() => cf.Lookup(continuing, section: activity, column: "Current")));
    }
}

using System.Data;
using System.Text.RegularExpressions;
using IvyPdf;
using IvyPdf.Layout;

namespace StatementPipeline.Rules;

/// <summary>
/// Named steps shared by the fields. Each returns the statement as a <see cref="DataTable"/> with the columns
/// Section | Label | Current - "Current" being the column of the filing's own period (see <see cref="CurrentColumn"/>).
/// Run one alone and print it (<c>p.Reset().BalanceSheet().ToMarkdown()</c>) to see what a field read.
/// </summary>
public static class Toolbox
{
    // ---- what a statement looks like -----------------------------------------------------------------------------------

    static readonly Regex BalanceSheetTitle = new(@"balance\s+sheets?|statements?\s+of\s+(financial\s+(position|condition)|condition|assets\s+and\s+liabilities)", RegexOptions.IgnoreCase);
    static readonly Regex CashFlowTitle = new(@"statements?\s+of\s+cash\s+flows?|cash\s+flows?\s+statements?", RegexOptions.IgnoreCase);

    // rows every balance sheet / cash-flow statement has, used to tell a statement from a summary or a note that quotes it
    static readonly Regex TotalAssets = new(@"^total assets$");
    static readonly Regex TotalLiabilitiesAndEquity = new(@"^total (liabilities|capitalization) and .*(equity|deficit|capital|liabilities)");
    static readonly Regex TotalCurrent = new(@"^total current (assets|liabilities)$");
    static readonly Regex TotalEquity = new(@"^total .*(equity|deficit)$");
    static readonly Regex NetCashOperating = new(@"^net cash .*operating activities|^cash .*operating activities");
    static readonly Regex NetCashInvesting = new(@"^net cash .*investing activities|^cash .*investing activities");
    static readonly Regex NetCashFinancing = new(@"^net cash .*financing activities|^cash .*financing activities");
    static readonly Regex IncomeTitle = new(@"statements?\s+of\s+(consolidated\s+)?(income|operations|earnings)|income\s+statements?", RegexOptions.IgnoreCase);
    static readonly Regex NetIncomeRow = new(@"^net (income|earnings|loss|\(loss\))");
    static readonly Regex RevenueRow = new(@"revenues?|sales");
    static readonly Regex PerShareRow = new(@"per (common )?share");
    static readonly Regex DepreciationRow = new(@"depreciation|amortization");

    static bool Has(IEnumerable<TableBlock> parts, Regex label) => parts.Any(t => t.RowIndex(label) >= 0);

    // ---- the statements -----------------------------------------------------------------------------------------------

    /// <summary>The balance sheet of the filing's own period (latest date column). A sheet printed as two tables (assets,
    /// then liabilities and equity) is read as one. Banks' "statement of financial condition" counts as a balance sheet.</summary>
    public static DataTable BalanceSheet(this PdfParser p)
    {
        var tables = p.Tables().ToList();
        var candidates = Enumerable.Range(0, tables.Count)
            .Where(i => tables[i].IsTitled(BalanceSheetTitle) || Has(new[] { tables[i] }, TotalAssets))   // a statement may lose its title in the layout
            .Select(i => (Parts: BalanceSheetParts(tables, i), First: i))
            .Select(x => (x.Parts, x.First, Score: BalanceSheetScore(x.Parts)))
            .ToList();
        foreach (var x in candidates) p.Trace($"BalanceSheet candidate p{x.Parts[0].Pages.First()} ({x.Parts.Count} table(s)) score {x.Score}");
        var best = candidates.Where(x => x.Score >= 2)
            .OrderByDescending(x => x.Score).ThenBy(x => x.First)        // equal score: the earlier one (the filer's own, not a subsidiary's or a schedule)
            .Select(x => x.Parts).FirstOrDefault();
        if (best == null)
            throw new ParserException($"BalanceSheet: none of {tables.Count} tables is titled like a balance sheet and has a 'Total assets' or 'Total liabilities and equity' row", p.SequenceName, p.ParsingHistory);
        p.Trace($"BalanceSheet: chose p{best[0].Pages.First()} with {best.Count} table(s)");
        return CheckBalances(p, StatementTable(p, "BalanceSheet", best));
    }

    /// <summary>The cash-flow statement for the period the filing reports (the longest of the latest-ending columns: year to
    /// date in a 10-Q, the year in a 10-K).</summary>
    public static DataTable CashFlowStatement(this PdfParser p)
    {
        var table = p.PickTable("cash flow statement", t =>
        {
            var one = new[] { t };
            int rows = new[] { NetCashOperating, NetCashInvesting, NetCashFinancing }.Count(r => Has(one, r));
            bool titled = t.IsTitled(CashFlowTitle), depreciation = Has(one, DepreciationRow);
            int length = Math.Min(t.RowCount(), 30) / 3;                 // a statement is longer than the summary that quotes it
            return (rows * 30 + (titled ? 15 : 0) + (depreciation ? 10 : 0) + length, $"{rows} of 3 net-cash rows, titled {titled}, depreciation row {depreciation}, {t.RowCount()} rows");
        }, minScore: 30).CurrentTable();
        var dt = StatementTable(p, "CashFlowStatement", new List<TableBlock> { table });
        return SectionsByActivity(p, dt);
    }

    /// <summary>The income statement for the filing's own period (year to date in a 10-Q) - for the figures the cash-flow
    /// statement does not start from: net income when the cash flow begins at "income from continuing operations".</summary>
    public static DataTable IncomeStatement(this PdfParser p)
    {
        var table = p.PickTable("income statement", t =>
        {
            var one = new[] { t };
            bool net = Has(one, NetIncomeRow), titled = t.IsTitled(IncomeTitle), revenue = Has(one, RevenueRow), perShare = Has(one, PerShareRow);
            return ((net ? 30 : 0) + (titled ? 15 : 0) + (revenue ? 10 : 0) + (perShare ? 10 : 0), $"net income row {net}, titled {titled}, revenue row {revenue}, per-share row {perShare}");
        }, minScore: 30).CurrentTable();
        return StatementTable(p, "IncomeStatement", new List<TableBlock> { table });
    }

    // ---- balance sheet pieces -----------------------------------------------------------------------------------------

    // the table at i and, while no "total liabilities and equity" row has appeared, the balance-sheet-titled tables right after it
    static List<TableBlock> BalanceSheetParts(List<TableBlock> tables, int i)
    {
        var parts = new List<TableBlock> { tables[i] };
        while (!Has(parts, TotalLiabilitiesAndEquity) && i + 1 < tables.Count && tables[i + 1].IsTitled(BalanceSheetTitle)
               && tables[i + 1].Pages.First() - parts[^1].Pages.Last() <= 1)
            parts.Add(tables[++i]);
        return parts;
    }

    // how many of the statement's signature rows the parts have, +1 when titled like a balance sheet; 0 unless it has the grand total
    static int BalanceSheetScore(List<TableBlock> parts)
    {
        int n = new[] { TotalAssets, TotalLiabilitiesAndEquity, TotalCurrent, TotalEquity }.Count(r => Has(parts, r));
        return Has(parts, TotalAssets) || Has(parts, TotalLiabilitiesAndEquity) ? n + (parts[0].IsTitled(BalanceSheetTitle) ? 1 : 0) : 0;
    }

    // assets = liabilities + equity in the chosen column: a sheet that does not balance was read from the wrong table or column
    static DataTable CheckBalances(PdfParser p, DataTable sheet)
    {
        decimal? assets = sheet.Rows.Cast<DataRow>().Where(r => TotalAssets.IsMatch(Normalised(r["Label"]))).Select(r => Amount(r["Current"])).FirstOrDefault(a => a != null);
        var others = sheet.Rows.Cast<DataRow>().Where(r => TotalLiabilitiesAndEquity.IsMatch(Normalised(r["Label"]))).Select(r => Amount(r["Current"])).Where(a => a != null).ToList();
        if (assets == null || others.Count == 0) { p.Trace("BalanceSheet: unchecked - no total assets or no total liabilities and equity row"); return sheet; }
        if (!others.Contains(assets))
            throw new ParserException($"BalanceSheet: total assets {assets} but total liabilities and equity {string.Join(" / ", others)} - the sheet was read from the wrong table or column", p.SequenceName, p.ParsingHistory);
        p.Trace($"BalanceSheet: balances (total assets = total liabilities and equity = {assets})");
        return sheet;
    }

    // ---- cash-flow pieces ---------------------------------------------------------------------------------------------

    // a row that opens a section: "Cash flows from operating activities:", "Investing activities" - not a total ("Net cash used in ...")
    static readonly Regex ActivityHeading = new(@"^((net )?cash flows?\b[^:]*?\b)?(operating|investing|financing) activities\b");
    static readonly Regex Activity = new(@"(operating|investing|financing)");

    /// <summary>The Section column of a cash-flow table set to the activity a row belongs to: "operating", "investing",
    /// "financing", or "other" (before the first heading, and after the financing total: exchange rates, supplemental data).
    /// The layout's own sections nest unreliably here ("Financing activities" can end up inside "Investing activities").</summary>
    static DataTable SectionsByActivity(PdfParser p, DataTable dt)
    {
        string current = "other";
        foreach (DataRow row in dt.Rows)
        {
            string label = Normalised(row["Label"]);
            bool heading = ActivityHeading.IsMatch(label);
            if (heading) current = Activity.Match(label).Value;
            row["Section"] = current;
            if (!heading && current == "financing" && NetCashFinancing.IsMatch(label)) current = "other";
        }
        foreach (DataRow row in dt.Rows.Cast<DataRow>().ToList())      // headings carry no amount: their job is done
            if (ActivityHeading.IsMatch(Normalised(row["Label"])) && Amount(row["Current"]) == null) row.Delete();
        dt.AcceptChanges();
        p.Trace("CashFlowStatement: sections by activity: " + string.Join(", ", dt.Rows.Cast<DataRow>().GroupBy(r => (string)r["Section"]).Select(g => $"{g.Key} {g.Count()} rows")));
        return dt;
    }

    static string Normalised(object label) => Regex.Replace(label.ToString()!.ToLowerInvariant().Replace('’', '\''), @"\s+", " ").Trim().TrimEnd(':').Trim();

    // ---- ladders and identities ---------------------------------------------------------------------------------------

    /// <summary>One rung of a ladder of wordings: this result when it found a value - or when it is ambiguous (two rows with
    /// different values: never guess past that) - else what the next rung finds.</summary>
    public static Found Or(this Found first, Func<Found> next)
        => first.Ok || (first.Why ?? "").StartsWith("ambiguous") ? first : next();

    /// <summary>Of the rows labelled like <paramref name="label"/> only those whose amount equals "Total assets" - the identity
    /// assets = liabilities + equity tells the grand total from look-alikes ("Total liabilities and equity" printed before the
    /// non-controlling interest). Unchanged when the sheet has no readable "Total assets".</summary>
    public static DataTable RowsEqualToTotalAssets(this DataTable balanceSheet, Regex label)
    {
        var assets = balanceSheet.Rows.Cast<DataRow>().Where(r => TotalAssets.IsMatch(Normalised(r["Label"]))).Select(r => Amount(r["Current"])).FirstOrDefault(a => a != null);
        if (assets == null) return balanceSheet;
        var copy = balanceSheet.Copy();
        foreach (DataRow r in copy.Rows.Cast<DataRow>().ToList())
            if (label.IsMatch(Normalised(r["Label"])) && Amount(r["Current"]) != assets) r.Delete();
        copy.AcceptChanges();
        return copy;
    }

    static readonly Regex SubEntityBlock = new(@"\b(group|segment|division|subsidiar(y|ies))\b", RegexOptions.IgnoreCase);

    /// <summary>The sheet without the rows printed inside a block of one part of the business ("Manufacturing group", "Finance
    /// group" inside Assets): their subtotals - a "Total current assets" of the manufacturing group - are not the filing's own.</summary>
    public static DataTable WithoutSubEntityBlocks(this DataTable balanceSheet)
    {
        var copy = balanceSheet.Copy();
        foreach (DataRow r in copy.Rows.Cast<DataRow>().ToList())
            if (SubEntityBlock.IsMatch((string)r["Section"])) r.Delete();
        copy.AcceptChanges();
        return copy;
    }

    // "$ 1,234.5" -> 1234.5, "(12)" -> -12, "—" -> null
    static decimal? Amount(object cell)
    {
        string text = cell.ToString()!.Replace("$", "").Replace(",", "").Replace(" ", "");
        bool negative = text.StartsWith("(") && text.EndsWith(")");
        return decimal.TryParse(text.Trim('(', ')'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var v) ? (negative ? -v : v) : null;
    }

    // ---- columns and tables -------------------------------------------------------------------------------------------

    /// <summary>Section | Label | Current for the parts of one statement: each part's current column renamed "Current", rows appended.</summary>
    static DataTable StatementTable(PdfParser p, string step, List<TableBlock> parts)
    {
        DataTable? all = null;
        foreach (var t in parts)
        {
            int c = CurrentColumn(p, step, t);
            var dt = t.ToDataTable(new TableReadOptions { SectionColumn = true });   // column 0 Section, 1 the label, 1 + k = table column k
            var keep = new[] { 0, 1, c + 1 };
            // the "~src" columns hold where each cell is on the page; they stay, so that a Lookup on this table can say where its value is
            for (int k = dt.Columns.Count - 1; k >= 0; k--) if (!keep.Contains(k) && !dt.Columns[k].ColumnName.StartsWith("~")) dt.Columns.RemoveAt(k);
            dt.Columns[1].ColumnName = "Label";
            dt.Columns[2].ColumnName = "Current";
            if (all == null) all = dt; else foreach (DataRow row in dt.Rows) all.ImportRow(row);
        }
        return all!;
    }

    /// <summary>The column of the filing's own period: the latest period end; among columns ending then, the longest period
    /// (nine months, not the quarter). End and length come from <c>ColumnPeriod</c>, else from the header text.</summary>
    static int CurrentColumn(PdfParser p, string step, TableBlock t)
    {
        var columns = Enumerable.Range(1, t.ColumnCount() - 1)
            .Select(c => (Column: c, Period: PeriodOf(t, c)))
            .Where(x => x.Period.End > 0).ToList();
        if (columns.Count == 0)
            throw new ParserException($"{step}: no column of the table on p{t.Pages.First()} says a date; headers: " +
                string.Join(" | ", Enumerable.Range(1, t.ColumnCount() - 1).Select(c => t.ColumnHeader(c))), p.SequenceName, p.ParsingHistory);
        var current = columns.OrderByDescending(x => x.Period.End).ThenByDescending(x => x.Period.Months).First();
        p.Trace($"{step}: p{t.Pages.First()} column {current.Column} '{t.ColumnHeader(current.Column)}' (end {current.Period.End}, {current.Period.Months} months) of {columns.Count} dated columns");
        return current.Column;
    }

    static readonly Regex Year = new(@"\b(20\d\d)\b");
    static readonly string[] MonthNames = { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" };

    // end as yyyymmdd (month and day 0 when the header says only the year or month); months 0 when unknown
    static (int End, int Months) PeriodOf(TableBlock t, int c)
    {
        var period = t.ColumnPeriod(c);
        string header = t.ColumnHeader(c).ToLowerInvariant();
        int end = period.End is DateTime d ? d.Year * 10000 + d.Month * 100 + d.Day : 0;
        if (end == 0 && Year.Matches(header).Count > 0)
        {
            int month = Array.FindIndex(MonthNames, m => Regex.IsMatch(header, @"\b" + m)) + 1;
            end = Year.Matches(header).Max(m => int.Parse(m.Value)) * 10000 + month * 100;
        }
        int months = period.Months is int m1 && m1 is >= 1 and <= 12 ? m1 : 0;
        return (end, months);
    }
}

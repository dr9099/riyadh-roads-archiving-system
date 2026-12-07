using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Riyadh.Archive.Core;

public enum DocumentKind { Supplies, Requests, Claims, Contracts }
public enum CalculationMode { Manual, LocalArithmetic }
public enum TaxMode { Inclusive, Exclusive, Manual }
public enum DocumentState { Draft, Saved }
public enum AccountRole { Employee, Administrator, Owner }

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; PropertyChanged?.Invoke(this, new(name)); return true;
    }
}

public sealed class LineItem : Observable
{
    string _item = "", _unit = "", _notes = "";
    decimal? _contracted, _requested, _received, _amount;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Item { get => _item; set => Set(ref _item, value); }
    public string Unit { get => _unit; set => Set(ref _unit, value); }
    public decimal? Contracted { get => _contracted; set => Set(ref _contracted, value); }
    public decimal? Requested { get => _requested; set => Set(ref _requested, value); }
    public decimal? Received { get => _received; set => Set(ref _received, value); }
    public decimal? Amount { get => _amount; set => Set(ref _amount, value); }
    public string Notes { get => _notes; set => Set(ref _notes, value); }
}

public sealed class CustomField : Observable
{
    string _label = "حقل إضافي", _value = "";
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Label { get => _label; set => Set(ref _label, value); }
    public string Value { get => _value; set => Set(ref _value, value); }
}

public sealed record Attachment(Guid Id, string FileName, string Sha256, long Length, string MediaType, DateTimeOffset AddedUtc);

public sealed class ArchiveDocument : Observable
{
    string _title = "", _number = "", _project = "", _network = "", _supplier = "", _location = "";
    string _person = "", _nationality = "", _job = "", _subject = "", _justification = "", _requestType = "أخرى";
    string _authorization = "", _variant = "", _templateNotes = "";
    DateTime? _documentDate, _authorizationDate;
    decimal? _manualTotal,_taxRate;
    CalculationMode _calculation;TaxMode _tax=TaxMode.Manual;
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public DocumentKind Kind { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public int Revision { get; set; }
    public DocumentState State { get; set; }
    public CalculationMode Calculation { get=>_calculation;set=>Set(ref _calculation,value); }
    public TaxMode Tax { get=>_tax;set=>Set(ref _tax,value); }
    public decimal? TaxRate {get=>_taxRate;set=>Set(ref _taxRate,value);}
    public string Title { get => _title; set => Set(ref _title, value); }
    public string Number { get => _number; set => Set(ref _number, value); }
    public string Project { get => _project; set => Set(ref _project, value); }
    public string Network { get => _network; set => Set(ref _network, value); }
    public string Supplier { get => _supplier; set => Set(ref _supplier, value); }
    public string Location { get => _location; set => Set(ref _location, value); }
    public string Person { get => _person; set => Set(ref _person, value); }
    public string Nationality { get => _nationality; set => Set(ref _nationality, value); }
    public string Job { get => _job; set => Set(ref _job, value); }
    public string Subject { get => _subject; set => Set(ref _subject, value); }
    public string Justification { get => _justification; set => Set(ref _justification, value); }
    public string RequestType { get => _requestType; set => Set(ref _requestType, value); }
    public string Authorization { get => _authorization; set => Set(ref _authorization, value); }
    public DateTime? AuthorizationDate { get => _authorizationDate; set => Set(ref _authorizationDate, value); }
    public DateTime? DocumentDate { get => _documentDate; set => Set(ref _documentDate, value); }
    public string Variant { get => _variant; set => Set(ref _variant, value); }
    public string TemplateNotes { get => _templateNotes; set => Set(ref _templateNotes, value); }
    public decimal? ManualTotal { get => _manualTotal; set => Set(ref _manualTotal, value); }
    public ObservableCollection<LineItem> Lines { get; set; } = [];
    public ObservableCollection<CustomField> CustomFields { get; set; } = [];
    public ObservableCollection<Attachment> Attachments { get; set; } = [];
    public DocumentLayout Layout { get; set; } = new();
    public DocumentTemplate? Template { get; set; }
    public int SchemaVersion { get; set; }=1;
}

public sealed record UserPreferences(CalculationMode Calculation = CalculationMode.Manual, bool Sounds = false, string InboxFolder = "");
public sealed record PersonalNote(Guid Id, string Title, string Text, DateTimeOffset UpdatedUtc, DateTimeOffset? ReminderUtc = null, int DailyRepeatCount=1);
public sealed record AuditEntry(Guid Id, Guid UserId, Guid DocumentId, string Action, string Reason, DateTimeOffset AtUtc, int Revision);
public sealed record OutboxEntry(Guid Id, Guid UserId, Guid DocumentId, int Revision, string Operation, DateTimeOffset CreatedUtc);
public sealed record RestoreCandidate(ArchiveDocument Document, string Disposition);
public sealed record CalculationResult(decimal? Total, decimal? Remaining, decimal? Surplus);

public static class ArchiveRules
{
    public static readonly string[] RequestTypes = ["سلف", "مشتريات", "تحويلات", "زيادة", "عهدة", "مكافأة", "أخرى"];
    public static string KindName(DocumentKind kind) => kind switch
    {
        DocumentKind.Supplies => "المشتريات", DocumentKind.Requests => "الطلبات", DocumentKind.Claims => "المستخلصات", _ => "العقود"
    };
    public static CalculationResult Calculate(ArchiveDocument document)
    {
        if (document.Calculation == CalculationMode.Manual) return new(document.ManualTotal, null, null);
        var relevant = document.Lines.Where(x => x.Requested.HasValue && x.Received.HasValue).ToArray();
        decimal? remaining = relevant.Length == 0 ? null : relevant.Sum(x => x.Requested!.Value - x.Received!.Value);
        // No inferred tax rate, cross-document quantities or implicit rounding.
        decimal? total = document.Lines.Any(x => x.Amount.HasValue) ? document.Lines.Sum(x => x.Amount ?? 0) : null;
        if(document.Tax==TaxMode.Manual)total=document.ManualTotal;
        if(document.Tax==TaxMode.Exclusive)total=document.TaxRate is >=0 and <=100?total*(1+document.TaxRate/100):null;
        return new(total, remaining, remaining.HasValue ? Math.Max(0, -remaining.Value) : null);
    }
}

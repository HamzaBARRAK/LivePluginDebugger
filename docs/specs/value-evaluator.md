# Value evaluator for Xrm.Workflow.Core

Status: requested by Live Plugin Debugger. To be implemented in the Dataverse Workflow Migrator repository (`src/Xrm.Workflow.Core`) and published as a NuGet package.

## 1. Purpose

Live Plugin Debugger runs a custom workflow activity (`CodeActivity`) locally. To prefill its input arguments, it reads the workflow XAML with `WorkflowXamlParser` and gets, for each input of a `CustomActivityStep`, a `ValueExpression`. The evaluator turns that expression into a value, using the record the workflow runs on.

The evaluator only computes values. It never calls Dataverse itself and never writes anything: record values come from an interface implemented by the caller.

## 2. Constraints

- `netstandard2.0`, no new dependency, no dependency on the Dataverse SDK (as for the rest of the library).
- No change to the existing parser API or model; only additions.
- Never throws for any expression produced by the parser: problems are reported in the result. Only a null `source` argument throws `ArgumentNullException`.
- Deterministic and culture independent: literals are parsed with the invariant culture (as the model stores them); the current time comes from the options.
- No reliance on the library's own assembly identity (no `Assembly.GetExecutingAssembly()` lookups, no resources read by assembly name): Live Plugin Debugger merges the library into its own DLL with ILRepack (`/internalize`).

## 3. API

Namespace `Xrm.Workflow.Core.Evaluation`.

```csharp
public static class ValueEvaluator
{
    /// <summary>
    /// Evaluates a value of the workflow for the record it runs on.
    /// A null expression (argument left empty in the designer) returns <see cref="EvaluationStatus.NotSet"/>.
    /// </summary>
    public static EvaluationResult Evaluate(ValueExpression? expression, IRecordValueSource source, EvaluationOptions? options = null);
}

public interface IRecordValueSource
{
    /// <summary>
    /// Value of a column of the primary record (<see cref="RecordKind.Primary"/>) or of a record reached through a lookup
    /// of the primary record (<see cref="RecordKind.Related"/>). Never called for other record kinds.
    /// Returns <see cref="EvaluatedValue.Null"/> when the column is empty or the lookup is empty,
    /// and null when the value cannot be read (unknown column, no access, record not found).
    /// </summary>
    EvaluatedValue? GetValue(RecordReference record, string attribute);
}

public sealed class EvaluationOptions
{
    /// <summary>Value of "Process > Execution Time" (<see cref="CurrentTimeValue"/>). Default: DateTime.UtcNow at the call.</summary>
    public DateTime? Now { get; set; }

    /// <summary>Formatting of numbers and dates joined into a text (<see cref="TextTemplate"/>). Default: invariant culture.</summary>
    public IFormatProvider? FormatProvider { get; set; }
}

public enum EvaluationStatus
{
    /// <summary>The value was computed.</summary>
    Complete,

    /// <summary>The value cannot be computed locally: the user must type it. See <see cref="EvaluationResult.Reason"/>.</summary>
    InputRequired,

    /// <summary>The argument has no value in the workflow (left empty in the designer).</summary>
    NotSet
}

public enum EvaluationReason
{
    None,
    RecordCreatedByStep,      // value of a record created by an earlier step
    StepOutput,               // output of an earlier custom activity or "Perform action" step
    UnknownRecord,            // RecordKind.Unknown
    UnknownExpression,        // UnknownValue
    UnsupportedLiteral,       // LiteralType.Other or a literal whose text cannot be parsed
    UnsupportedOperator,      // OperationValue with an operator not listed in section 4
    InvalidOperands,          // operand count or kinds not valid for the operator
    NullOperand,              // an operand of an operation is null
    DivisionByZero,
    ValueUnavailable          // IRecordValueSource returned null
}

public sealed class EvaluationResult
{
    public EvaluationStatus Status { get; }

    /// <summary>True when <see cref="Status"/> is <see cref="EvaluationStatus.Complete"/>.</summary>
    public bool IsComplete { get; }

    /// <summary>Computed value; null unless complete.</summary>
    public EvaluatedValue? Value { get; }

    public EvaluationReason Reason { get; }

    /// <summary>Readable explanation in English, naming the step, output, column or operator involved. Null when complete.</summary>
    public string? Message { get; }
}

public enum ValueKind
{
    Null, String, Integer, Decimal, Double, Money, Boolean, OptionSet, EntityReference, DateTime, Duration, PartyList
}

public sealed class EvaluatedValue
{
    public static EvaluatedValue Null { get; }

    public ValueKind Kind { get; }

    /// <summary>
    /// CLR value by kind: string, int, decimal, double, decimal (Money), bool, int (OptionSet value),
    /// <see cref="RecordId"/>, DateTime (UTC), <see cref="DurationValue"/>, IReadOnlyList&lt;RecordId&gt; (PartyList); null for Null.
    /// </summary>
    public object? Value { get; }

    /// <summary>
    /// Text used when the value is joined into a text: the label of a choice, the name of a looked-up record
    /// (as the workflow engine does), otherwise the value formatted with the options' format provider.
    /// </summary>
    public string? DisplayText { get; }

    // Factory methods, one per kind: FromString, FromInteger, FromDecimal, FromDouble, FromMoney, FromBoolean,
    // FromOptionSet(int value, string? label), FromEntityReference(string entity, Guid id, string? name),
    // FromDateTime, FromDuration, FromPartyList.

    /// <summary>
    /// Conversion to the kind of the activity argument: Integer to Decimal / Double / Money, Decimal to Money / Double,
    /// Money to Decimal, OptionSet to Integer and back, any kind to String (DisplayText), Null to any kind.
    /// False when the conversion is not one of these.
    /// </summary>
    public bool TryConvert(ValueKind target, out EvaluatedValue? converted);
}

public readonly struct RecordId
{
    public RecordId(string entity, Guid id, string? name = null);
    public string Entity { get; }
    public Guid Id { get; }
    public string? Name { get; }
}
```

## 4. What is computed

| Expression | Result |
| --- | --- |
| `LiteralValue` String, Integer, Decimal, Double, Money, Boolean, OptionSet, DateTime | Complete, typed value parsed from `Text` with the invariant culture. DateTime is returned in UTC. |
| `LiteralValue` EntityReference | Complete, `RecordId(Entity, Guid.Parse(Text))`. |
| `LiteralValue` Null | Complete, `EvaluatedValue.Null`. |
| `LiteralValue` Other, or unparsable text | InputRequired, `UnsupportedLiteral`. |
| `FieldValue` on the primary record or a related record | The value returned by `IRecordValueSource`. An empty column or an empty lookup gives Complete with `Null`. |
| `TextTemplate` | Complete string: the parts joined, each part's `DisplayText`, a null part giving an empty string. InputRequired if any part is. |
| `FirstNonNullValue` | The first complete non-null candidate. InputRequired if a candidate before it is InputRequired (the first non-null value cannot be known). Complete with `Null` if all candidates are null. |
| `CurrentTimeValue` | Complete, `EvaluationOptions.Now`. |
| `DurationValue` | Complete, kind Duration (used as an operand). |
| `PartyListValue` | Complete PartyList when every party evaluates to an EntityReference; InputRequired otherwise. |
| `OperationValue` `Add`, `Subtract`, `Multiply`, `Divide` on numbers | Complete, kind of the first operand (Integer, Decimal, Double or Money); Integer division keeps the decimal result as Decimal. |
| `OperationValue` `Add`, `Subtract` with a DateTime and a Duration | Complete DateTime, adding years, months, days, hours and minutes in that order (calendar arithmetic, UTC). |
| `OperationValue` `AddMinutes`, `AddHours`, `AddDays`, `AddWeeks`, `AddMonths`, `AddYears` and the matching `Subtract…` with a DateTime and a number | Complete DateTime. |

## 5. What requires input

| Expression | Reason |
| --- | --- |
| `FieldValue` on `RecordKind.CreatedByStep` | `RecordCreatedByStep`: the record does not exist when the activity is run alone. |
| `FieldValue` on `RecordKind.Unknown` | `UnknownRecord`. |
| `StepOutputValue` | `StepOutput`: the earlier step is not run. The message names the step and the output. |
| `UnknownValue` | `UnknownExpression`: the message quotes the expression. |
| `OperationValue` with another operator | `UnsupportedOperator`: the message names the operator. |
| Operation with a wrong operand count or kinds (for example a text in `Multiply`) | `InvalidOperands`. |
| Operation with a null operand | `NullOperand`: the workflow engine's behaviour is not reproduced; the user decides. |
| `Divide` by zero | `DivisionByZero`. |
| `IRecordValueSource` returned null | `ValueUnavailable`: the message names the record and the column. |

A null expression (argument left empty) returns `NotSet`, not `InputRequired`: the caller then applies the activity's `[Default]` value or asks the user.

Nested expressions propagate the first `InputRequired` result found, depth first, with its reason and message.

## 6. Tests expected (in `tests/Xrm.Workflow.Core.Tests`)

Tests use a fake `IRecordValueSource` (dictionary keyed by record and column) and a fixed `EvaluationOptions.Now`.

Corpus (`corpus/synthetic`):

1. `syn-03-waits-custom-v5.xaml`, custom activity `WMRef.Activities.CalculateDiscount` (step `CustomActivityStep3`):
   - `Revenue` (primary `revenue`) gives the Money from the source;
   - `Employees` (primary `numberofemployees`) gives the Integer from the source;
   - `Account` (empty in the XAML) gives `NotSet`;
   - the same inputs give `ValueUnavailable` when the source returns null.
2. `syn-03-waits-custom-v5.xaml`, `WaitStep1`: `AddDays(createdon, 2)` gives `createdon + 2 days`.
3. `syn-03-waits-custom-v5.xaml`, second custom activity of the last wait (5.0.0.0 shape): each input is evaluated or reported, without exception.
4. `syn-03-waits-custom-v5.xaml`, `UpdateStep4`: the value `CustomActivityStep3.Summary` gives `StepOutput`, and the message names `CustomActivityStep3` and `Summary`.
5. `syn-01-update-create.xaml`: the text with a dynamic part gives the joined text; "Add days" on the execution time gives `Now + n days`; the Boolean and choice literals give typed values; the lookup to the primary record gives an EntityReference.
6. `syn-05-action-text-add.xaml`: the text joined with `Add` gives the joined text, using the `DisplayText` of a lookup; `SelectFirstNonNull` gives the first non-null value and skips null ones; the "Perform action" output reused later gives `StepOutput`.
7. `syn-06-waits-email-child.xaml`: "date column plus an offset" gives the date plus the duration; the e-mail with a fixed sender and a lookup recipient gives a PartyList of two records.
8. `syn-07-assign-template.xaml`: the fixed user of the Assign step gives an EntityReference to `systemuser`.
9. Every `ValueExpression` of every corpus file that parses evaluates without exception, with a source that returns a value for every column and with one that returns null for every column.

Unit tests (no corpus):

10. One test per `LiteralType`, including Null and Other.
11. Culture independence: the same results under `fr-FR` and `en-US` (decimal separator, dates).
12. `TextTemplate` with a choice and a lookup uses their labels; with a null part, an empty string.
13. `FirstNonNullValue` with an `InputRequired` candidate before a non-null one gives `InputRequired`.
14. Each operator of section 4 with Integer, Decimal, Double and Money operands; `Divide` by zero; a null operand; an unknown operator; a text operand in `Multiply`.
15. DateTime plus a Duration of 1 month from January 31 (calendar arithmetic), and the `Subtract…` operators.
16. `RecordKind.CreatedByStep` and `RecordKind.Unknown` never call the source.
17. `TryConvert`: every allowed conversion, and a refused one (for example Boolean to DateTime).
18. Nested expression: an `InputRequired` part inside a `TextTemplate` inside a `FirstNonNullValue` propagates its reason and message.

## 7. Packaging

- Package id `HamzaBarrak.Xrm.Workflow.Core`, dated version as for the other packages (for example `1.2026.12.21`), MIT licence, `netstandard2.0`, XML documentation included, no dependencies.
- The existing parser and model are unchanged: Dataverse Workflow Migrator keeps working as is.
- Live Plugin Debugger references the package with a fixed version and merges it into its own DLL with ILRepack (`/internalize`). It never ships `Xrm.Workflow.Core.dll` as a separate file, so it cannot conflict with the copy installed by Dataverse Workflow Migrator in XrmToolBox.

## 8. Out of scope

- Evaluating conditions (`ConditionExpression`).
- Running earlier steps of the workflow, or chaining their outputs.
- Any call to Dataverse from the library.

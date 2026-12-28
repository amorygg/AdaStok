namespace AdaStok.Core;

public enum ErrorKind { NotFound, Forbidden, SecondStepRequired, Conflict, Invalid }

/// <summary>A stable code for the caller to translate. Names carries people or items the message should list.</summary>
public sealed record Error(ErrorKind Kind, string Code, string? Field = null, IReadOnlyList<string>? Names = null)
{
    public static readonly Error NotFound = new(ErrorKind.NotFound, "not_found");
    public static Error Conflict(string code, string? field = null, IReadOnlyList<string>? names = null) => new(ErrorKind.Conflict, code, field, names);
    public static Error Invalid(string code, string? field = null) => new(ErrorKind.Invalid, code, field);
}

/// <summary>For values the compiler does not convert by itself, such as interfaces and base classes.</summary>
public static class Outcome
{
    public static Outcome<T> Of<T>(T value) => value;
}

public sealed class Outcome<T>
{
    private readonly T? _value;

    private Outcome(T? value, Error? error) => (_value, Error) = (value, error);

    public Error? Error { get; }
    public bool Ok => Error is null;
    public T Value => Ok ? _value! : throw new InvalidOperationException($"No value: {Error!.Code}");

    public static implicit operator Outcome<T>(T value) => new(value, null);
    public static implicit operator Outcome<T>(Error error) => new(default, error);
}

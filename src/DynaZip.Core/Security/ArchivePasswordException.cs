namespace DynaZip.Core.Security;

/// <summary>Why an entry could not be decrypted.</summary>
public enum PasswordProblem
{
    /// <summary>The entry is encrypted and no password was given.</summary>
    Required,

    /// <summary>The password given is not the one the entry was encrypted with.</summary>
    Incorrect,
}

/// <summary>Thrown when an encrypted entry needs a password, or the password given is wrong.</summary>
public sealed class ArchivePasswordException : Exception
{
    public ArchivePasswordException(string entryName, PasswordProblem problem)
        : base(problem == PasswordProblem.Required
            ? $"\"{entryName}\" is encrypted. A password is needed."
            : $"Wrong password for \"{entryName}\".")
    {
        EntryName = entryName;
        Problem = problem;
    }

    public ArchivePasswordException() : this(string.Empty, PasswordProblem.Required) { }

    public ArchivePasswordException(string message) : base(message) { EntryName = string.Empty; }

    public ArchivePasswordException(string message, Exception innerException) : base(message, innerException) { EntryName = string.Empty; }

    public string EntryName { get; }

    public PasswordProblem Problem { get; }
}

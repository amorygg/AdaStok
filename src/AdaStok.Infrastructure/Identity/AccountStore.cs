using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Identity;

/// <summary>
/// Encrypts authenticator secrets and recovery codes before they reach the database, so a stolen backup does not contain
/// anybody's second step.
/// </summary>
public sealed class AccountStore(IdentityDb db, IDataProtectionProvider protection) : UserOnlyStore<AppUser, IdentityDb, Guid>(db)
{
    private const string Mark = "enc:";
    private readonly IDataProtector _protector = protection.CreateProtector("second-step");

    public override Task SetTokenAsync(AppUser user, string loginProvider, string name, string? value, CancellationToken cancel) =>
        base.SetTokenAsync(user, loginProvider, name, value is null ? null : Mark + _protector.Protect(value), cancel);

    public override async Task<string?> GetTokenAsync(AppUser user, string loginProvider, string name, CancellationToken cancel) =>
        await base.GetTokenAsync(user, loginProvider, name, cancel) is not { } stored ? null
            : stored.StartsWith(Mark, StringComparison.Ordinal) ? _protector.Unprotect(stored[Mark.Length..]) : stored;
}

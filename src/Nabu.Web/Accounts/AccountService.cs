using System.ComponentModel.DataAnnotations;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Nabu.Core.Email;
using Nabu.Core.Events;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Email;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Localization;
using Nabu.Infrastructure.Workspaces;

namespace Nabu.Web.Accounts;

/// <summary>Result of an account command: errors are safe to show next to the form.</summary>
public sealed record AccountResult(bool Succeeded, IReadOnlyList<string> Errors, NabuUser? User = null)
{
    public static AccountResult Fail(params string[] errors) => new(false, errors);

    public static AccountResult Ok(NabuUser? user = null) => new(true, [], user);
}

/// <summary>
/// SEC-01, SEC-02, USR-01 to USR-04: creates accounts (first account, self-registration, invitation sign-up) and
/// sends confirmation and reset emails. Account and workspace are created in one transaction. Each email is written in
/// its recipient's language and formats (L10N-06): the culture of their profile, not that of the request.
/// </summary>
public sealed partial class AccountService(
    UserManager<NabuUser> users,
    NabuDbContext db,
    WorkspaceService workspaces,
    WorkspaceSlugs slugs,
    IEmailQueue email,
    IPublicUrls urls,
    IDomainEvents events,
    TimeProvider time,
    Security.PasswordResetEmailLimiter resetEmails,
    IStringLocalizer<SharedResource> l,
    ILogger<AccountService> logger)
{
    private static readonly EmailAddressAttribute EmailFormat = new();
    private static string? s_dummyHash;

    public Task<bool> AnyUsersAsync(CancellationToken cancellationToken) => db.Users.AnyAsync(cancellationToken);

    /// <summary>Creates the first account (EmailConfirmed: the person proved access to the server log) as Owner of a new workspace.</summary>
    public Task<AccountResult> CreateFirstAccountAsync(string workspaceName, string displayName, string emailAddress, string password, CancellationToken cancellationToken) =>
        CreateAccountAsync(displayName, emailAddress, password, emailConfirmed: true, workspaceName, SignInMethods.Setup, cancellationToken: cancellationToken);

    /// <summary>
    /// SEC-16: creates an account that signs in with Microsoft only (no password). The address is treated as
    /// confirmed because Microsoft asserted it; with <paramref name="workspaceName"/> the account owns a new workspace,
    /// bound to <paramref name="entraTenantId"/> when that is a work or school tenant.
    /// </summary>
    public Task<AccountResult> CreateMicrosoftAccountAsync(
        MicrosoftIdentity identity,
        string? workspaceName,
        string? entraTenantId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return identity.Email is null
            ? Task.FromResult(AccountResult.Fail(l["Your Microsoft account doesn't share an email address, so Nabu can't create an account for it."]))
            : CreateAccountAsync(
                identity.DisplayName ?? identity.Email,
                identity.Email,
                password: null,
                emailConfirmed: true,
                workspaceName,
                SignInMethods.Microsoft,
                new UserLoginInfo(MicrosoftSignIn.Scheme, identity.ProviderKey, MicrosoftSignIn.DisplayName),
                EntraTenants.IsOrganisation(entraTenantId) ? entraTenantId : null,
                cancellationToken);
    }

    /// <summary>
    /// SEC-04 (ADR 0036): creates an account that signs in with an OpenID Connect provider only (no password). The
    /// address is treated as confirmed because the provider asserted it as verified; with <paramref name="workspaceName"/>
    /// (the first account of the server) the account owns a new workspace.
    /// </summary>
    public Task<AccountResult> CreateExternalAccountAsync(ExternalIdentity identity, string? workspaceName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return identity.Email is null
            ? Task.FromResult(AccountResult.Fail(l["Your {0} account doesn't share an email address, so Nabu can't create an account for it.", identity.ProviderName]))
            : CreateAccountAsync(
                identity.DisplayName ?? identity.Email,
                identity.Email,
                password: null,
                emailConfirmed: true,
                workspaceName,
                identity.Scheme,
                new UserLoginInfo(identity.Scheme, identity.ProviderKey, identity.ProviderName),
                cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Self-registration (only when <c>AllowSelfRegistration</c> is on): a new account that owns a new workspace and
    /// must confirm its email. If the address already has an account, that person gets an email instead, and the
    /// caller shows the same "check your email" page either way (no account enumeration).
    /// </summary>
    public async Task<AccountResult> RegisterAsync(string workspaceName, string displayName, string emailAddress, string password, CancellationToken cancellationToken)
    {
        var existing = await users.FindByEmailAsync(emailAddress.Trim());
        if (existing is not null)
        {
            using (CultureScope.For(existing.Culture))
            {
                email.Queue(EmailTemplates.AccountAlreadyExists(l, existing.Email!, urls.Absolute("/Account/Login"), urls.Absolute("/Account/ForgotPassword")));
            }

            await db.SaveChangesAsync(cancellationToken);
            return AccountResult.Ok();
        }

        var result = await CreateAccountAsync(displayName, emailAddress, password, emailConfirmed: false, workspaceName, SignInMethods.Registration, cancellationToken: cancellationToken);
        if (result.Succeeded)
        {
            await SendConfirmationEmailAsync(result.User!, cancellationToken);
        }

        return result;
    }

    /// <summary>USR-04: a new account created from an invitation link (the link proves the address).</summary>
    public async Task<AccountResult> RegisterFromInvitationAsync(InvitationDetails invitation, string displayName, string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invitation);
        var result = await CreateAccountAsync(displayName, invitation.Email, password, emailConfirmed: true, workspaceName: null, SignInMethods.Invitation, cancellationToken: cancellationToken);
        if (!result.Succeeded)
        {
            return result;
        }

        var accepted = await workspaces.AcceptInvitationAsync(invitation.Id, result.User!, cancellationToken);
        return accepted.Succeeded ? result : AccountResult.Fail(accepted.Error!);
    }

    public async Task SendConfirmationEmailAsync(NabuUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        var token = Encode(await users.GenerateEmailConfirmationTokenAsync(user));
        var link = urls.Absolute($"/Account/ConfirmEmail?userId={user.Id:D}&code={token}");
        using (CultureScope.For(user.Culture))
        {
            email.Queue(EmailTemplates.ConfirmEmail(l, user.Email!, user.DisplayName, link));
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Queues a reset link if the address belongs to a confirmed account; silently does nothing otherwise. SEC-11: an
    /// account gets at most a few reset emails an hour (<see cref="Security.PasswordResetEmailLimiter"/>); beyond that the
    /// request is ignored, with the same answer, so the limit reveals nothing about the address.
    /// </summary>
    public async Task RequestPasswordResetAsync(string emailAddress, CancellationToken cancellationToken)
    {
        var user = await users.FindByEmailAsync((emailAddress ?? string.Empty).Trim());

        // SEC-08 (ADR 0037): an API key's service account has no address; it is never emailed.
        if (user is null || !user.EmailConfirmed || user.IsServiceAccount)
        {
            return;
        }

        if (!resetEmails.TryAcquire(user.Id))
        {
            LogResetLimited(user.Id);
            return;
        }

        var token = Encode(await users.GeneratePasswordResetTokenAsync(user));
        using (CultureScope.For(user.Culture))
        {
            email.Queue(EmailTemplates.PasswordReset(l, user.Email!, urls.Absolute($"/Account/ResetPassword?userId={user.Id:D}&code={token}")));
        }

        await db.SaveChangesAsync(cancellationToken);
        LogResetRequested(user.Id);
    }

    /// <summary>Equalises timing for unknown accounts so sign-in cannot be used to find registered addresses.</summary>
    public void SimulatePasswordCheck(string? password)
    {
        var dummy = new NabuUser();
        s_dummyHash ??= users.PasswordHasher.HashPassword(dummy, Guid.NewGuid().ToString());
        users.PasswordHasher.VerifyHashedPassword(dummy, s_dummyHash, password ?? string.Empty);
    }

    public static string Encode(string token) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

    public static string? Decode(string? code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(code));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private async Task<AccountResult> CreateAccountAsync(
        string displayName,
        string emailAddress,
        string? password,
        bool emailConfirmed,
        string? workspaceName,
        string source,
        UserLoginInfo? login = null,
        string? entraTenantId = null,
        CancellationToken cancellationToken = default)
    {
        var address = (emailAddress ?? string.Empty).Trim();
        var name = WorkspaceService.CleanName(displayName);
        if (!EmailFormat.IsValid(address) || address.Length > 256)
        {
            return AccountResult.Fail(l["Enter a valid email address."]);
        }

        if (name.Length == 0)
        {
            return AccountResult.Fail(l["Enter your name."]);
        }

        if (workspaceName is not null && WorkspaceService.CleanName(workspaceName).Length == 0)
        {
            return AccountResult.Fail(l["Enter a workspace name."]);
        }

        // User and workspace are created together; the strategy retries the whole unit on transient failures.
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async ct =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var user = new NabuUser
            {
                UserName = address,
                Email = address,
                EmailConfirmed = emailConfirmed,
                DisplayName = name.Length > NabuUser.DisplayNameMaxLength ? name[..NabuUser.DisplayNameMaxLength] : name,
                CreatedUtc = time.GetUtcNow().UtcDateTime,
            };
            var created = password is null ? await users.CreateAsync(user) : await users.CreateAsync(user, password);
            if (created.Succeeded && login is not null)
            {
                created = await users.AddLoginAsync(user, login);
            }

            if (!created.Succeeded)
            {
                return new AccountResult(false, [.. created.Errors.Select(Describe)]);
            }

            // ADR 0022: the account's events are written with it (each attempt starts from a cleared change tracker).
            events.Raise(new UserCreated(user.Id, address, source) { ActorUserId = user.Id });
            var workspace = workspaceName is null ? null : workspaces.StageWorkspace(workspaceName, user.Id, entraTenantId);
            await db.SaveChangesAsync(ct);
            if (workspace is not null)
            {
                // USR-11 (ADR 0034): the new workspace's address, from its name.
                await slugs.AssignAsync(workspace.Id, ct);
            }

            await transaction.CommitAsync(ct);
            LogAccountCreated(user.Id, workspaceName is not null);
            return AccountResult.Ok(user);
        }, cancellationToken);
    }

    private string Describe(IdentityError error) => error.Code switch
    {
        nameof(IdentityErrorDescriber.DuplicateEmail) or nameof(IdentityErrorDescriber.DuplicateUserName) =>
            l["An account with this email address already exists. Sign in instead."],
        nameof(IdentityErrorDescriber.LoginAlreadyAssociated) => l["This Microsoft account is already linked to another Nabu account."],
        _ => error.Description,
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {UserId} created (new workspace: {CreatedWorkspace})")]
    private partial void LogAccountCreated(Guid userId, bool createdWorkspace);

    [LoggerMessage(Level = LogLevel.Information, Message = "Password reset requested for account {UserId}")]
    private partial void LogResetRequested(Guid userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Password reset for account {UserId} not sent: too many reset emails for it recently")]
    private partial void LogResetLimited(Guid userId);
}

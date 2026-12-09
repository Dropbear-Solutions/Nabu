using System.Globalization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nabu.Core.Accounts;

namespace Nabu.Infrastructure.Identity;

/// <summary>
/// SEC-17: <c>Identity:Password</c> and <c>Identity:Lockout</c> are bound to Identity's own option types, validated
/// at start-up and copied into <see cref="IdentityOptions"/>, so the pages, the browser check and the server check
/// all read one policy.
/// </summary>
public static class IdentityPolicy
{
    public const string PasswordSection = "Identity:Password";
    public const string LockoutSection = "Identity:Lockout";

    public static IServiceCollection AddNabuIdentityPolicy(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<PasswordOptions>().Bind(configuration.GetSection(PasswordSection)).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<IValidateOptions<PasswordOptions>, PasswordOptionsValidator>();
        services.AddOptions<LockoutOptions>().Bind(configuration.GetSection(LockoutSection)).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<IValidateOptions<LockoutOptions>, LockoutOptionsValidator>();
        services.AddOptions<IdentityOptions>().Configure<IOptions<PasswordOptions>, IOptions<LockoutOptions>>((identity, password, lockout) =>
        {
            identity.Password = password.Value;
            identity.Lockout = lockout.Value;
        });
        services.AddSingleton(sp => ToRules(sp.GetRequiredService<IOptions<PasswordOptions>>().Value));

        // NFR-09 (ADR 0073): the block list of guessable passwords, with the operator's own list if there is one.
        services.AddOptions<PasswordCheckOptions>().Bind(configuration.GetSection(PasswordSection)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<PasswordCheckOptions>, PasswordCheckOptionsValidator>();
        services.AddSingleton<PasswordBlockList>();

        // NFR-09 (Q14): the breached password check, off unless the operator turns it on. The client logs nothing: its
        // address holds the start of the password's hash.
        services.AddOptions<BreachedPasswordCheckOptions>().Bind(configuration.GetSection(BreachedPasswordCheckOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<BreachedPasswordCheckOptions>, BreachedPasswordCheckOptionsValidator>();
        services.AddHttpClient(BreachedPasswordChecker.ClientName).RemoveAllLoggers();
        services.AddSingleton<BreachedPasswordChecker>();

        // ASVS 11.4.2: PBKDF2-HMAC-SHA512 with OWASP's iteration count. Older hashes are replaced at the next sign-in.
        services.Configure<PasswordHasherOptions>(options => options.IterationCount = PasswordHashing.IterationCount);
        return services;
    }

    public static PasswordRules ToRules(PasswordOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new PasswordRules(
            options.RequiredLength,
            options.RequiredUniqueChars,
            options.RequireDigit,
            options.RequireLowercase,
            options.RequireUppercase,
            options.RequireNonAlphanumeric);
    }
}

/// <summary>Refuses weak or contradictory password settings at start-up with a message naming the setting.</summary>
internal sealed class PasswordOptionsValidator : IValidateOptions<PasswordOptions>
{
    public const int MinimumLength = 8;
    public const int MaximumLength = 128;

    public ValidateOptionsResult Validate(string? name, PasswordOptions options)
    {
        var failures = new List<string>();
        if (options.RequiredLength < MinimumLength)
        {
            failures.Add(Invariant($"{IdentityPolicy.PasswordSection}:RequiredLength is {options.RequiredLength}; it must be at least {MinimumLength}."));
        }
        else if (options.RequiredLength > MaximumLength)
        {
            failures.Add(Invariant($"{IdentityPolicy.PasswordSection}:RequiredLength is {options.RequiredLength}; it must be at most {MaximumLength}."));
        }

        if (options.RequiredUniqueChars < 0 || options.RequiredUniqueChars > options.RequiredLength)
        {
            failures.Add(Invariant($"{IdentityPolicy.PasswordSection}:RequiredUniqueChars is {options.RequiredUniqueChars}; it must be between 0 and RequiredLength ({options.RequiredLength})."));
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>SEC-11: lockout must stay on and be meaningful.</summary>
internal sealed class LockoutOptionsValidator : IValidateOptions<LockoutOptions>
{
    public ValidateOptionsResult Validate(string? name, LockoutOptions options)
    {
        var failures = new List<string>();
        if (options.MaxFailedAccessAttempts is < 1 or > 100)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{IdentityPolicy.LockoutSection}:MaxFailedAccessAttempts is {options.MaxFailedAccessAttempts}; it must be between 1 and 100."));
        }

        if (options.DefaultLockoutTimeSpan < TimeSpan.FromMinutes(1) || options.DefaultLockoutTimeSpan > TimeSpan.FromDays(30))
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{IdentityPolicy.LockoutSection}:DefaultLockoutTimeSpan is {options.DefaultLockoutTimeSpan}; it must be between 00:01:00 and 30.00:00:00."));
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

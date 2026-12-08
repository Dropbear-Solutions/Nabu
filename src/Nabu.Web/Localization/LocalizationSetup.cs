using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Nabu.Web.Accounts;

namespace Nabu.Web.Localization;

/// <summary>
/// L10N-01 and L10N-06 (ADR 0029): the request's culture formats dates and numbers (the person's profile choice, else
/// the browser's), and its UI culture picks the language of the text, from <see cref="UiCultures.Available"/>.
/// Every piece of text goes through <see cref="SharedResource"/> (server) or <see cref="ClientResource"/> (scripts).
/// </summary>
public static class LocalizationSetup
{
    public static IServiceCollection AddNabuLocalization(this IServiceCollection services)
    {
        services.AddLocalization(options => options.ResourcesPath = "Resources");

        services.AddSingleton<Microsoft.AspNetCore.Mvc.DataAnnotations.IValidationAttributeAdapterProvider, LocalizedValidationAttributeAdapterProvider>();

        // Services in Nabu.Infrastructure ask for the plain IStringLocalizer: it is the shared resource.
        services.AddSingleton<IStringLocalizer>(provider => provider.GetRequiredService<IStringLocalizerFactory>().Create(typeof(SharedResource)));

        // Model binding messages ("The value '' is invalid.") come from the shared resource too.
        services.AddOptions<MvcOptions>().Configure<IStringLocalizerFactory>((options, factory) =>
        {
            var l = factory.Create(typeof(SharedResource));
            var messages = options.ModelBindingMessageProvider;
            messages.SetAttemptedValueIsInvalidAccessor((value, field) => l["The value '{0}' is not valid for {1}.", value, field]);
            messages.SetMissingBindRequiredValueAccessor(field => l["A value for {0} was not provided.", field]);
            messages.SetMissingKeyOrValueAccessor(() => l["A value is required."]);
            messages.SetMissingRequestBodyRequiredValueAccessor(() => l["A non-empty request body is required."]);
            messages.SetNonPropertyAttemptedValueIsInvalidAccessor(value => l["The value '{0}' is not valid.", value]);
            messages.SetNonPropertyUnknownValueIsInvalidAccessor(() => l["The value is not valid."]);
            messages.SetNonPropertyValueMustBeANumberAccessor(() => l["The field must be a number."]);
            messages.SetUnknownValueIsInvalidAccessor(field => l["The value is not valid for {0}.", field]);
            messages.SetValueIsInvalidAccessor(value => l["The value '{0}' is not valid.", value]);
            messages.SetValueMustBeANumberAccessor(field => l["{0} must be a number.", field]);
            messages.SetValueMustNotBeNullAccessor(value => l["The value '{0}' is not valid.", value]);
        });

        services.Configure<RequestLocalizationOptions>(options =>
        {
            options.SetDefaultCulture(Cultures.Default);
            options.AddSupportedCultures([.. Cultures.Supported.Select(c => c.Name)]);
            options.AddSupportedUICultures([.. UiCultures.Available]);
            options.FallBackToParentCultures = true;
            options.FallBackToParentUICultures = true;
            options.RequestCultureProviders.Clear();

            // USR-01: a signed-in person's profile choice; the language follows it where a translation exists.
            options.RequestCultureProviders.Add(new CustomRequestCultureProvider(context =>
                Task.FromResult(context.User.FindFirst(NabuClaimTypes.Culture)?.Value is { } culture && Cultures.IsSupported(culture)
                    ? new ProviderCultureResult(culture)
                    : null)));
            options.RequestCultureProviders.Add(new AcceptLanguageHeaderRequestCultureProvider());
        });

        return services;
    }
}

using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc.DataAnnotations;
using Microsoft.Extensions.Localization;

namespace Nabu.Web.Localization;

/// <summary>
/// L10N-01 (ADR 0029): validation attributes without their own message (including the [Required] MVC adds to
/// non-nullable properties) get the English template as their message, so the shared resource translates it, in the
/// browser's data-val-* attributes and on the server alike.
/// </summary>
internal sealed class LocalizedValidationAttributeAdapterProvider : IValidationAttributeAdapterProvider
{
    private readonly ValidationAttributeAdapterProvider _inner = new();

    public IAttributeAdapter? GetAttributeAdapter(ValidationAttribute attribute, IStringLocalizer? stringLocalizer)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        if (attribute.ErrorMessage is null && attribute.ErrorMessageResourceName is null && attribute.ErrorMessageResourceType is null)
        {
            SetDefaultMessage(attribute);
        }

        return _inner.GetAttributeAdapter(attribute, stringLocalizer);
    }

    private static void SetDefaultMessage(ValidationAttribute attribute)
    {
        switch (attribute)
        {
            case RequiredAttribute:
                attribute.ErrorMessage = "{0} is required.";
                break;
            case StringLengthAttribute { MinimumLength: > 0 }:
                attribute.ErrorMessage = "{0} must be between {2} and {1} characters.";
                break;
            case StringLengthAttribute:
                attribute.ErrorMessage = "{0} must be at most {1} characters.";
                break;
            case MaxLengthAttribute:
                attribute.ErrorMessage = "{0} must be at most {1} characters.";
                break;
            case MinLengthAttribute:
                attribute.ErrorMessage = "{0} must be at least {1} characters.";
                break;
            case RangeAttribute:
                attribute.ErrorMessage = "{0} must be between {1} and {2}.";
                break;
            case EmailAddressAttribute:
                attribute.ErrorMessage = "Enter a valid email address.";
                break;
            case CompareAttribute:
                attribute.ErrorMessage = "{0} and {1} don't match.";
                break;
            case UrlAttribute:
                attribute.ErrorMessage = "Enter a full web address, starting with https://.";
                break;
            case RegularExpressionAttribute:
                attribute.ErrorMessage = "{0} is not in the expected format.";
                break;
        }
    }
}

using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Nabu.Web.Pages;

internal static class ModelStateExtensions
{
    /// <summary>
    /// Pages with two forms bind both inputs on every post; this drops the other form's entries (the input itself
    /// and its properties) so only the submitted form is validated.
    /// </summary>
    public static void RemoveInput(this ModelStateDictionary modelState, string prefix)
    {
        ArgumentNullException.ThrowIfNull(modelState);
        foreach (var key in modelState.Keys.Where(k => k == prefix || k.StartsWith(prefix + ".", StringComparison.Ordinal)).ToList())
        {
            modelState.Remove(key);
        }
    }
}

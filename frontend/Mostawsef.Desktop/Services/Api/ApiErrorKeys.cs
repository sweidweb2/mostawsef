using Mostawsef.Desktop.Services.Local;

namespace Mostawsef.Desktop.Services.Api;

/// <summary>The resource keys of the load-failure texts for an <see cref="ApiError"/> (shown by the ErrorState control).</summary>
public static class ApiErrorKeys
{
    public static string? Title(ApiError? error) => error switch
    {
        null => null,
        ApiError.Unreachable => "Error.UnreachableTitle",
        ApiError.Timeout => "Error.TimeoutTitle",
        _ => "Error.Title",
    };

    public static string? Description(ApiError? error) => error switch
    {
        null => null,
        ApiError.Unreachable => "Error.UnreachableDescription",
        ApiError.Timeout => "Error.TimeoutDescription",
        _ => "Error.Description",
    };

    /// <summary>Toast / form-level text when a write or action fails on the wire.</summary>
    public static string Action(ApiError error) => error switch
    {
        ApiError.Unreachable => "Login.ServerUnreachable",
        ApiError.Timeout => "Error.Timeout",
        _ => "Error.RequestFailed",
    };

    /// <summary>
    /// Toast key for a failed action outside a form (e.g. a delete): the connection text when the server could not be
    /// reached, else the problem's <c>ErrorCode.&lt;code&gt;</c> when it is translated, else the generic failure.
    /// </summary>
    public static string ActionFailure(IApiResult result, LocalizationService localization)
    {
        if (result.Error is ApiError.Unreachable or ApiError.Timeout)
        {
            return Action(result.Error);
        }

        var codeKey = result.Problem?.Code is { } code ? "ErrorCode." + code : null;
        return codeKey is not null && localization.Get(codeKey) != codeKey ? codeKey : "Error.RequestFailed";
    }
}

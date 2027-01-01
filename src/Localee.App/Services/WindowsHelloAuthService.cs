using System;
using System.Threading.Tasks;
using Windows.Security.Credentials.UI;

namespace Localee.App.Services;

public static class WindowsHelloAuthService
{
    public static async Task<bool> IsAvailableAsync()
    {
        try
        {
            var availability = await UserConsentVerifier.CheckAvailabilityAsync();
            return availability == UserConsentVerifierAvailability.Available;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> VerifyAsync(IntPtr windowHandle, string message)
    {
        var prompt = string.IsNullOrWhiteSpace(message) ? "Unlock Localee" : message;
        try
        {
            if (windowHandle != IntPtr.Zero)
            {
                var interopResult = await UserConsentVerifierInterop.RequestVerificationForWindowAsync(windowHandle, prompt);
                return interopResult == UserConsentVerificationResult.Verified;
            }
        }
        catch
        {
            // Fall through to the non-windowed API.
        }

        try
        {
            var result = await UserConsentVerifier.RequestVerificationAsync(prompt);
            return result == UserConsentVerificationResult.Verified;
        }
        catch
        {
            return false;
        }
    }
}

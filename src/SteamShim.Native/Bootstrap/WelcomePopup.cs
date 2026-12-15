using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    /// <summary>
    /// Windows welcome dialog for WelcomeGuard: MessageBoxTimeoutA closes
    /// itself after ten seconds and never blocks the game thread. Test
    /// harnesses set STEAMSHIM_QUIET=1 to keep automated runs invisible.
    /// Uses the thread primitives already imported by the outer class.
    /// </summary>
    internal sealed class WelcomePopup : IWelcomePlatform
    {
        public void ShowWelcome()
        {
            if (Environment.GetEnvironmentVariable("STEAMSHIM_QUIET") is "1" or "true")
            {
                return;
            }

            var thread = Native.CreateThread(
                0,
                0,
                (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&WelcomeThread,
                0,
                0,
                0
            );
            if (thread != 0)
            {
                Native.CloseHandle(thread);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint WelcomeThread(nint argument)
    {
        _ = argument;
        try
        {
            _ = MessageBoxTimeoutA(0, WelcomeGuard.Message, WelcomeGuard.Caption, 0x200040, 0, 10_000);
        }
        catch
        {
            // The welcome dialog must never take the process down.
        }

        return 0;
    }
}

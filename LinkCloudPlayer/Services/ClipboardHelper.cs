using System.Runtime.InteropServices;
using System.Windows;

namespace LinkCloudPlayer.Services;

public static class ClipboardHelper
{
    /// <summary>
    /// Copies text. Another app holding the clipboard open makes this fail
    /// now and then (CLIPBRD_E_CANT_OPEN), so it retries briefly.
    /// </summary>
    public static bool TrySetText(string text)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, copy: true);
                return true;
            }
            catch (COMException)
            {
                Thread.Sleep(40);
            }
            catch (ExternalException)
            {
                Thread.Sleep(40);
            }
        }
        return false;
    }
}

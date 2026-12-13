using System.Runtime.InteropServices;

namespace Rootout.Views;

/// <summary>
/// Yönetici yardımcı sürecindeki ikinci onay penceresi (yerel Windows ileti kutusu; uygulama penceresi açılmaz).
/// Pencere yükseltilmiş süreçte olduğu için normal yetkili programlar ona tıklama/tuş gönderemez (UIPI).
/// Varsayılan düğme "Hayır"dır; Enter'a yanlışlıkla basmak hiçbir şey yaptırmaz.
/// </summary>
internal static class ElevationConfirmDialog
{
    private const uint MbYesNo = 0x00000004;
    private const uint MbIconWarning = 0x00000030;
    private const uint MbDefButton2 = 0x00000100;
    private const uint MbSetForeground = 0x00010000;
    private const uint MbTopMost = 0x00040000;
    private const int IdYes = 6;

    public static bool Confirm(string title, string text)
        => MessageBoxW(IntPtr.Zero, text, title, MbYesNo | MbIconWarning | MbDefButton2 | MbSetForeground | MbTopMost) == IdYes;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}

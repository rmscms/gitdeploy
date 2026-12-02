using System;
using System.Windows;
using Forms = System.Windows.Forms;
using GitDeployPro.Windows;

namespace GitDeployPro.Services
{
    public class NotificationService
    {
        /// <summary>
        /// Optional tray balloon hook (registered by MainWindow when NotifyIcon exists).
        /// Makes critical alerts visible even when the app is minimized.
        /// </summary>
        public static Action<string, string, Forms.ToolTipIcon>? TrayBalloonHook { get; set; }

        public void ShowToast(string title, string message)
        {
            try
            {
                if (System.Windows.Application.Current == null)
                {
                    return;
                }

                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    var toast = new ToastWindow(title, message);
                    var owner = WindowOwnerService.ResolveOwner();
                    WindowOwnerService.ShowOwned(toast, preferredOwner: owner);
                });
            }
            catch
            {
                // Ignore toast errors on unsupported systems.
            }
        }

        /// <summary>
        /// In-app toast + Windows tray balloon (when available). Use for critical actions like modem reboot.
        /// </summary>
        public void ShowWindowsAlert(
            string title,
            string message,
            Forms.ToolTipIcon icon = Forms.ToolTipIcon.Warning)
        {
            ShowToast(title, message);
            try
            {
                TrayBalloonHook?.Invoke(title ?? string.Empty, message ?? string.Empty, icon);
            }
            catch
            {
                // Tray may be unavailable.
            }
        }
    }
}

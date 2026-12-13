using System;
using System.Runtime.InteropServices;
using System.Windows;

namespace FolderPeek.Native
{
    public static class DpiHelper
    {
        public struct MonitorDpiInfo
        {
            public IntPtr MonitorHandle;
            public double DpiScaleX;
            public double DpiScaleY;
            public Rect WorkAreaDip;
            public Rect MonitorAreaDip;
            public Rect WorkAreaPhysical;
        }

        public struct PopupPlacementResult
        {
            public double Left;
            public double Top;
            public bool IsFlippedUpward;
            public int PhysX;
            public int PhysY;
            public int PhysWidth;
            public int PhysHeight;
        }

        public static MonitorDpiInfo GetMonitorDpiInfoFromPoint(Point physicalPt)
        {
            var pt = new Win32.POINT { X = (int)Math.Round(physicalPt.X), Y = (int)Math.Round(physicalPt.Y) };
            IntPtr hMonitor = Win32.MonitorFromPoint(pt, Win32.MONITOR_DEFAULTTONEAREST);

            var mi = new Win32.MONITORINFO();
            mi.cbSize = Marshal.SizeOf<Win32.MONITORINFO>();
            Win32.GetMonitorInfo(hMonitor, ref mi);

            double scaleX = 1.0;
            double scaleY = 1.0;

            try
            {
                if (Win32.GetDpiForMonitor(hMonitor, Win32.MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0)
                {
                    if (dpiX > 0) scaleX = dpiX / 96.0;
                    if (dpiY > 0) scaleY = dpiY / 96.0;
                }
            }
            catch
            {
                scaleX = 1.0;
                scaleY = 1.0;
            }

            if (scaleX <= 0.0) scaleX = 1.0;
            if (scaleY <= 0.0) scaleY = 1.0;

            double workLeft = mi.rcWork.Left / scaleX;
            double workTop = mi.rcWork.Top / scaleY;
            double workWidth = mi.rcWork.Width / scaleX;
            double workHeight = mi.rcWork.Height / scaleY;

            double monLeft = mi.rcMonitor.Left / scaleX;
            double monTop = mi.rcMonitor.Top / scaleY;
            double monWidth = mi.rcMonitor.Width / scaleX;
            double monHeight = mi.rcMonitor.Height / scaleY;

            return new MonitorDpiInfo
            {
                MonitorHandle = hMonitor,
                DpiScaleX = scaleX,
                DpiScaleY = scaleY,
                WorkAreaDip = new Rect(workLeft, workTop, workWidth, workHeight),
                MonitorAreaDip = new Rect(monLeft, monTop, monWidth, monHeight),
                WorkAreaPhysical = new Rect(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Width, mi.rcWork.Height)
            };
        }

        public static Rect PhysicalRectToDip(Rect physicalRect, double scaleX, double scaleY)
        {
            return new Rect(
                physicalRect.Left / scaleX,
                physicalRect.Top / scaleY,
                physicalRect.Width / scaleX,
                physicalRect.Height / scaleY
            );
        }

        public static PopupPlacementResult CalculatePopupPlacement(
            Rect folderDipRect,
            double windowWidthDip,
            double windowHeightDip,
            MonitorDpiInfo monInfo,
            double gapDip = 8.0)
        {
            Rect workAreaDip = monInfo.WorkAreaDip;
            double scaleX = monInfo.DpiScaleX;
            double scaleY = monInfo.DpiScaleY;

            double targetX = folderDipRect.Left + (folderDipRect.Width - windowWidthDip) / 2.0;
            double finalX = Math.Max(workAreaDip.Left + 4.0, Math.Min(targetX, workAreaDip.Right - windowWidthDip - 4.0));

            double targetBottomY = folderDipRect.Bottom + gapDip;
            double finalY = targetBottomY;
            bool isFlippedUpward = false;

            // 若下方超出工作区底边（避让任务栏），向上翻转
            if (targetBottomY + windowHeightDip > workAreaDip.Bottom)
            {
                double targetTopY = folderDipRect.Top - windowHeightDip - gapDip;
                if (targetTopY >= workAreaDip.Top)
                {
                    finalY = targetTopY;
                    isFlippedUpward = true;
                }
                else
                {
                    finalY = Math.Max(workAreaDip.Top + 4.0, workAreaDip.Bottom - windowHeightDip - 4.0);
                }
            }

            int physW = Math.Max(1, (int)Math.Round(windowWidthDip * scaleX));
            int physH = Math.Max(1, (int)Math.Round(windowHeightDip * scaleY));

            int minPhysX = (int)Math.Round(monInfo.WorkAreaPhysical.Left);
            int maxPhysX = (int)Math.Round(monInfo.WorkAreaPhysical.Right) - physW;
            int physX = (int)Math.Round(finalX * scaleX);
            if (maxPhysX >= minPhysX)
            {
                physX = Math.Max(minPhysX, Math.Min(physX, maxPhysX));
            }

            int minPhysY = (int)Math.Round(monInfo.WorkAreaPhysical.Top);
            int maxPhysY = (int)Math.Round(monInfo.WorkAreaPhysical.Bottom) - physH;
            int physY = (int)Math.Round(finalY * scaleY);
            if (maxPhysY >= minPhysY)
            {
                physY = Math.Max(minPhysY, Math.Min(physY, maxPhysY));
            }

            return new PopupPlacementResult
            {
                Left = physX / scaleX,
                Top = physY / scaleY,
                IsFlippedUpward = isFlippedUpward,
                PhysX = physX,
                PhysY = physY,
                PhysWidth = physW,
                PhysHeight = physH
            };
        }
    }
}

using System;
using System.Diagnostics;

namespace ImageCanvas
{
    static class ToastTests
    {
        public static void Run() { App.CheckToast(); }
    }

    sealed unsafe partial class App
    {
        internal static void CheckToast()
        {
            App a = new App();
            a.Toast("first");
            long second = Stopwatch.Frequency, end = a.toastEnd;
            Check(!a.toastTimerArmed && a.ToastOpacity(end - second) == 1 && a.animating,
                "A windowless toast must fall back to frame updates");

            // Model a successful wakeup timer without creating a window or waiting five seconds.
            a.toastTimerArmed = true; a.animating = false;
            Check(a.ToastOpacity(end - second) == 1 && !a.animating, "Static toast requested another frame");
            Check(Math.Abs(a.ToastOpacity(end - second * 15 / 100) - .5) < .001 && a.animating,
                "The final 300 ms must animate");
            a.toastTimerArmed = false; a.animating = false; a.dirty = false;
            a.toastEnd -= 4 * second;
            long oldEnd = a.toastEnd;
            a.Toast("replacement");
            Check(a.dirty && a.toast == "replacement" && a.ToastOpacity(oldEnd) == 1,
                "Replacing a toast must restart its lifetime");
            a.animating = false;
            Check(a.ToastOpacity(a.toastEnd) == 0 && a.toast == null && !a.animating,
                "An expired toast must leave the canvas idle");
        }
    }
}

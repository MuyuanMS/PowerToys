// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Runtime.InteropServices;

namespace Awake.Core.Native
{
    /// <summary>
    /// Turns "this handle got signaled" into a message for the main window.
    /// </summary>
    /// <remarks>
    /// Awake waits on two kernel objects: the event the PowerToys runner uses to ask it to exit,
    /// and the process it is bound to. A thread pool wait leaves the waiting to the kernel, so no
    /// thread of Awake's own sits blocked on either. When a handle is signaled, a pool thread
    /// runs the callback below, which does nothing but post a message; everything that follows
    /// happens on the main thread, in the same message loop as every other event Awake reacts to.
    /// </remarks>
    internal static unsafe class NativeWait
    {
        /// <summary>
        /// Posts <paramref name="message"/> to the window once <paramref name="handle"/> is
        /// signaled. The wait fires once.
        /// </summary>
        /// <returns>The wait, or zero when it could not be created.</returns>
        internal static nint Register(nint handle, uint message)
        {
            nint wait = Bridge.CreateThreadpoolWait(&OnSignaled, (void*)(nuint)message, null);
            if (wait != 0)
            {
                Bridge.SetThreadpoolWait(wait, handle, null);
            }

            return wait;
        }

        [UnmanagedCallersOnly]
        private static void OnSignaled(nint instance, nint context, nint wait, uint waitResult)
        {
            _ = TrayHelper.PostToSelf((uint)context);
        }
    }
}

using System;

namespace TurboHTTP.Unity
{
    internal interface IMainThreadDispatchWorkItem
    {
        void Execute();
        void Fail(Exception exception);
    }
}

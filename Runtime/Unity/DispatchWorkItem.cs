using System;

namespace TurboHTTP.Unity
{
    internal sealed class DispatchWorkItem : IMainThreadDispatchWorkItem
    {
        private readonly Action _execute;
        private readonly Action<Exception> _fail;

        public DispatchWorkItem(Action execute, Action<Exception> fail)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _fail = fail ?? throw new ArgumentNullException(nameof(fail));
        }

        public void Execute()
        {
            _execute();
        }

        public void Fail(Exception exception)
        {
            _fail(exception);
        }
    }
}

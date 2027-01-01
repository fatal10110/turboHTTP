using System;
using System.Collections.Generic;
using System.Globalization;
using NUnit.Framework;

namespace TurboHTTP.Tests
{
    /// <summary>
    /// Records which items a loop visited, for the CatchLoop* fixtures (#1324): a loop that goes on after a caught
    /// exception must visit every item once and in order.
    /// </summary>
    /// <remarks>
    /// The items are written as one character each, by index: <c>'.'</c> completes, <c>'X'</c> throws. The failure
    /// message shows the visited indexes and the exception that left the loop, so a result XML alone tells a loop
    /// that stopped early from one that read a wrong index.
    /// </remarks>
    internal sealed class CatchLoopTrace
    {
        // Far above any item count here. A loop that lost its place may never end: recording stops and OnOverrun runs.
        private const int MaxEntries = 64;

        private readonly string _items;
        private readonly List<string> _entries = new List<string>();
        private Exception _escaped;

        public CatchLoopTrace(string items)
        {
            _items = items;
        }

        public int Count => _items.Length;

        /// <summary>Called for each visit past the bound, to make the loop under test end (empty its list).</summary>
        public Action OnOverrun { get; set; }

        public string FirstToLast => Join(firstToLast: true);

        public string LastToFirst => Join(firstToLast: false);

        public bool Throws(int index) => _items[index] == 'X';

        /// <summary>Records the item, then throws when it is a throwing one.</summary>
        public void Visit(int index)
        {
            Record(index.ToString(CultureInfo.InvariantCulture));
            if (Throws(index))
                throw new InvalidOperationException("item " + index.ToString(CultureInfo.InvariantCulture) + " throws on purpose");
        }

        public void Record(string entry)
        {
            lock (_entries)
            {
                if (_entries.Count < MaxEntries)
                {
                    _entries.Add(entry);
                    return;
                }
            }

            OnOverrun?.Invoke();
        }

        /// <summary>Runs the loop and keeps what it lets out, for <see cref="AssertVisited"/>.</summary>
        public void Run(Action loop)
        {
            try
            {
                loop();
            }
            catch (Exception ex)
            {
                _escaped = ex;
            }
        }

        /// <summary>Fails unless the entries, separated by spaces, are <paramref name="expected"/> and nothing escaped.</summary>
        public void AssertVisited(string expected)
        {
            string visited;
            lock (_entries)
                visited = string.Join(" ", _entries);

            if (_escaped != null)
                visited += " then " + _escaped.GetType().Name;

            Assert.AreEqual(expected, visited, "items \"" + _items + "\"; escaped: " + (_escaped?.ToString() ?? "nothing"));
        }

        private string Join(bool firstToLast)
        {
            var entries = new string[_items.Length];
            for (int i = 0; i < entries.Length; i++)
                entries[i] = (firstToLast ? i : entries.Length - 1 - i).ToString(CultureInfo.InvariantCulture);
            return string.Join(" ", entries);
        }
    }
}

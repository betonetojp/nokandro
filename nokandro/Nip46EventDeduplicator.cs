namespace nokandro
{
    /// <summary>
    /// Thread-safe bounded FIFO event ID deduplicator for NIP-46 multi-relay reception.
    /// Avoids clearing the whole set on overflow so in-flight duplicates and short-term replays stay suppressed.
    /// </summary>
    public sealed class Nip46EventDeduplicator
    {
        private readonly int _maxCapacity;
        private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _order = new();
        private readonly object _lock = new();

        public Nip46EventDeduplicator(int maxCapacity = 2000)
        {
            _maxCapacity = Math.Max(1, maxCapacity);
        }

        public bool TryMarkProcessed(string? eventId)
        {
            if (string.IsNullOrEmpty(eventId))
                return true;

            lock (_lock)
            {
                if (_seen.Contains(eventId))
                    return false;

                while (_seen.Count >= _maxCapacity && _order.Count > 0)
                {
                    var oldest = _order.Dequeue();
                    _seen.Remove(oldest);
                }

                _seen.Add(eventId);
                _order.Enqueue(eventId);
                return true;
            }
        }
    }
}

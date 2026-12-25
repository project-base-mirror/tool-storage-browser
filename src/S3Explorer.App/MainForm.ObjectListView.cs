using S3Explorer.Core;

namespace S3Explorer.App;

internal sealed partial class MainForm
{
    private sealed class ObjectListView : ListView
    {
        private S3ObjectEntry[] _entries = [];
        private ListViewItem? _parent;
        private ListViewItem? _more;
        // WinForms requests the same row separately for its icon, subitems and tooltip.
        private readonly ListViewItem?[] _rowCache = new ListViewItem[128];

        public ObjectListView() => DoubleBuffered = true;

        public bool ShowingSummary => !VirtualMode && Items.Count > 0 && Items[0].Tag is null;

        public sealed record Position(ObjectEntryIdentity? Top, ObjectEntryIdentity? Focus, ObjectEntryIdentity[] Selected);

        public Position CapturePosition() => new(Items.Count > 0 ? Identity(TopItem?.Tag) : null, Identity(FocusedItem?.Tag),
            SelectedIndices.Cast<int>().Select(index => Identity(TagAt(index))).OfType<ObjectEntryIdentity>().ToArray());

        private static ObjectEntryIdentity? Identity(object? tag) => tag is S3ObjectEntry entry
            ? new(entry.Key, entry.IsDirectory) : null;

        public void RestorePosition(Position position)
        {
            var selected = position.Selected.ToHashSet();
            var focus = position.Focus;
            var top = position.Top;
            BeginUpdate();
            try
            {
                for (var i = 0; i < Items.Count && (top is not null || focus is not null || selected.Count != 0); i++)
                {
                    if (Identity(TagAt(i)) is not { } key) continue;
                    if (selected.Remove(key)) SelectedIndices.Add(i);
                    if (focus == key) { Items[i].Focused = true; focus = null; }
                    if (top == key) { TopItem = Items[i]; top = null; }
                }
            }
            finally { EndUpdate(); }
        }

        public object? TagAt(int index)
        {
            if (!VirtualMode) return Items[index].Tag;
            if (_parent is not null)
            {
                if (index == 0) return _parent.Tag;
                index--;
            }
            return index < _entries.Length ? _entries[index] : _more?.Tag;
        }

        public void ClearRows()
        {
            if (VirtualMode)
            {
                VirtualListSize = 0;
                _entries = [];
                Array.Clear(_rowCache);
                DisposeNavigationRows();
            }
            else
            {
                var parent = Items.Count > 0 && Items[0].Tag is ParentDirectoryTag ? Items[0] : null;
                Items.Clear();
                parent?.Font.Dispose();
            }
        }

        public void ShowRows(S3ObjectEntry[] entries, bool showParent, bool showMore, bool paged)
        {
            // A single page fits in the native list. Once paging starts, keep the
            // owner-data handle for this directory, including on the final page.
            if (!paged && (!VirtualMode || VirtualListSize == 0))
            {
                VirtualMode = false;
                SynchronizeObjectRows(this, entries, showParent, showMore);
                return;
            }

            var selected = SelectedIndices.Cast<int>().Select(TagAt).ToArray();
            var focused = FocusedItem?.Tag;
            BeginUpdate();
            try
            {
                SelectedIndices.Clear();
                if (FocusedItem is { } oldFocus) oldFocus.Focused = false;
                if (!VirtualMode)
                {
                    ClearRows();
                    VirtualMode = true;
                }
                _entries = entries;
                Array.Clear(_rowCache);
                if (showParent) _parent ??= CreateParentDirectoryItem(Font);
                if (showMore) _more ??= CreateLoadMoreItem(Font);
                VirtualListSize = entries.Length + (showParent ? 1 : 0) + (showMore ? 1 : 0);

                // Indices change after a merge or filter. Restore the exact key and
                // directory kind, including if the server updated the file's metadata.
                if (showParent) RestoreNavigationRow(0, _parent!);
                if (showMore) RestoreNavigationRow(VirtualListSize - 1, _more!);
                var keys = selected.OfType<S3ObjectEntry>()
                    .Select(entry => new ObjectEntryIdentity(entry.Key, entry.IsDirectory)).ToHashSet();
                var focus = focused as S3ObjectEntry;
                for (var i = 0; i < entries.Length && (keys.Count > 0 || focus is not null); i++)
                {
                    var entry = entries[i];
                    var index = showParent ? i + 1 : i;
                    if (keys.Remove(new(entry.Key, entry.IsDirectory))) SelectedIndices.Add(index);
                    if (focus is not null && focus.Key == entry.Key && focus.IsDirectory == entry.IsDirectory)
                    {
                        Items[index].Focused = true;
                        focus = null;
                    }
                }
                Invalidate();
            }
            finally { EndUpdate(); }

            void RestoreNavigationRow(int index, ListViewItem row)
            {
                if (selected.Contains(row.Tag)) SelectedIndices.Add(index);
                if (Equals(focused, row.Tag)) Items[index].Focused = true;
            }
        }

        protected override void OnRetrieveVirtualItem(RetrieveVirtualItemEventArgs e)
        {
            var index = e.ItemIndex - (_parent is null ? 0 : 1);
            if (index < 0)
                e.Item = _parent;
            else if (index == _entries.Length)
                e.Item = _more!;
            else
            {
                ref var row = ref _rowCache[index % _rowCache.Length];
                if (row is null || !ReferenceEquals(row.Tag, _entries[index]))
                    row = CreateObjectItem(_entries[index]);
                e.Item = row;
            }
        }

        protected override void OnSearchForVirtualItem(SearchForVirtualItemEventArgs e)
        {
            if (!e.IsTextSearch || string.IsNullOrEmpty(e.Text)) return;
            for (var offset = 0; offset < VirtualListSize; offset++)
            {
                var index = (Math.Max(0, e.StartIndex) + offset) % VirtualListSize;
                var name = TagAt(index) switch
                {
                    S3ObjectEntry entry => entry.Name,
                    ParentDirectoryTag => _parent!.Text,
                    _ => _more!.Text
                };
                if (!name.StartsWith(e.Text, StringComparison.CurrentCultureIgnoreCase)) continue;
                e.Index = index;
                return;
            }
        }

        private void DisposeNavigationRows()
        {
            _parent?.Font.Dispose();
            _more?.Font.Dispose();
            _parent = _more = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeNavigationRows();
            base.Dispose(disposing);
        }
    }
}

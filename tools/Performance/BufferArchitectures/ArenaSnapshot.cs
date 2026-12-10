namespace RustText.Performance.Buffers;

// Explicitly read-only. A point-edit experiment copies the owned arrays; it is not a persistent arena editor.
internal sealed class ArenaSnapshot
{
    private readonly struct Entry(Summary sum, int childStart, int childCount, int start, int length)
    {
        internal readonly Summary Sum = sum;
        internal readonly int ChildStart = childStart, ChildCount = childCount, Start = start, Length = length;
    }
    private readonly char[] _text;
    private readonly Entry[] _entries;
    private readonly int[] _edges;
    private readonly int _root;
    internal int Length => _text.Length;
    internal int Entries => _entries.Length;
    internal long ArrayPayloadBytes => _text.Length * 2L + _edges.Length * 4L + _entries.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<Entry>();
    internal ArenaSnapshot(IBuffer source)
    {
        _text = new char[source.Length]; source.CopyTo(0, _text);
        var entries = new List<Entry>(); var edges = new List<int>(); var level = new List<int>();
        for (var start = 0; start < _text.Length; start += 1024)
        {
            var count = Math.Min(1024, _text.Length - start); level.Add(entries.Count);
            entries.Add(new(Summary.From(_text.AsSpan(start,count)), -1, 0, start, count));
        }
        if(level.Count==0){entries.Add(new(default,-1,0,0,0));level.Add(0);}
        while(level.Count>1)
        {
            var next=new List<int>();
            for(var start=0;start<level.Count;start+=16)
            {
                var count=Math.Min(16,level.Count-start);var sum=default(Summary);var edge=edges.Count;
                for(var i=0;i<count;i++){var child=level[start+i];edges.Add(child);sum=Summary.Add(sum,entries[child].Sum);}
                next.Add(entries.Count);entries.Add(new(sum,edge,count,-1,sum.Length));
            }
            level=next;
        }
        _entries=entries.ToArray();_edges=edges.ToArray();_root=level[0];
    }
    private ArenaSnapshot(char[] text,Entry[] entries,int[] edges,int root){_text=text;_entries=entries;_edges=edges;_root=root;}
    internal void CopyTo(int offset,Span<char> output)=>_text.AsSpan(offset,output.Length).CopyTo(output);
    internal Location Locate(int offset)
    {
        var sum=Prefix(_root,offset);return new(sum.Lfs,sum.Suffix);
    }
    private Summary Prefix(int index,int length)
    {
        var entry=_entries[index];if(length==entry.Sum.Length)return entry.Sum;if(length==0)return default;
        if(entry.ChildCount==0)return Summary.From(_text.AsSpan(entry.Start,length));
        var result=default(Summary);
        for(var i=0;i<entry.ChildCount;i++){var child=_edges[entry.ChildStart+i];var take=Math.Min(length,_entries[child].Sum.Length);result=Summary.Add(result,Prefix(child,take));length-=take;if(length==0)break;}
        return result;
    }
    internal ArenaSnapshot CopyAndEdit(int offset,char value)
    {
        var text=(char[])_text.Clone();var entries=(Entry[])_entries.Clone();text[offset]=value;
        Span<int> parents=stackalloc int[32];var depth=0;var current=_root;var relative=offset;
        while(entries[current].ChildCount>0)
        {
            parents[depth++]=current;var node=entries[current];
            for(var i=0;i<node.ChildCount;i++){var child=_edges[node.ChildStart+i];if(relative<entries[child].Sum.Length){current=child;break;}relative-=entries[child].Sum.Length;}
        }
        var leaf=entries[current];entries[current]=new(Summary.From(text.AsSpan(leaf.Start,leaf.Length)),-1,0,leaf.Start,leaf.Length);
        while(depth>0)
        {
            current=parents[--depth];var entry=entries[current];var sum=default(Summary);
            for(var i=0;i<entry.ChildCount;i++)sum=Summary.Add(sum,entries[_edges[entry.ChildStart+i]].Sum);
            entries[current]=new(sum,entry.ChildStart,entry.ChildCount,entry.Start,entry.Length);
        }
        return new(text,entries,_edges,_root);
    }
}

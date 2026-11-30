using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace RustText.Performance.Buffers;

internal static class BufferExperiments
{
    private static readonly (string Name, Func<string, IBuffer> Create)[] Factories =
    [
        ("rope", text => new AvaloniaBuffer(text)), ("sum", text => new SumTreeBuffer(text)),
        ("piece", text => new PieceTreeBuffer(text)), ("utf8", text => new SumTreeBuffer(text, true))
    ];
    internal static void Verify(string directory)
    {
        Directory.CreateDirectory(directory);
        var checks = 0;
        foreach (var raw in new[] { "", "a\r\nb\rc\n", "Кириллица\t漢字🙂e\u0301\nآخر", new string('a',1023)+"🙂"+new string('b',4095)+"\r\nlast\n", new string('x',32770)+"\n" })
        {
            var text = Normalize(raw);
            foreach (var factory in Factories)
            {
                var buffer = factory.Create(text);
                Check(buffer, text);
                foreach (var offset in Enumerable.Range(0, text.Length + 1).Where(i => i < 100 || i % 127 == 0 || i == text.Length))
                {
                    var expected = Locate(text, offset);
                    Require(buffer.Locate(offset) == expected && buffer.OffsetAt(expected.Line, expected.Column) == offset, "logical mapping"); checks++;
                }
            }
        }
        foreach (var factory in Factories)
        {
            var random = new Random(160);
            var text = "🙂start\n" + new string('a', 5000) + "\nКириллица é 漢字\n";
            var buffer = factory.Create(text);
            var snapshots = new List<(object Snapshot, string Text)>();
            var history = new List<string> { text };
            for (var step = 0; step < 3000; step++)
            {
                var start = Boundary(text, random.Next(text.Length + 1));
                var end = Boundary(text, Math.Min(text.Length, start + random.Next(7)));
                var inserted = new[] { "", "x", "🙂", "中", "e\u0301", "\n", "я\t" }[random.Next(7)];
                if (end == start && inserted.Length == 0) inserted = "x";
                if (step % 67 == 0) snapshots.Add((buffer.Snapshot(), text));
                buffer.Replace(start, end - start, inserted);
                text = text.Remove(start, end - start).Insert(start, inserted); history.Add(text);
                Check(buffer, text);
                if (buffer is PieceTreeBuffer piece) piece.Validate();
                var offset = random.Next(text.Length + 1); var location = Locate(text, offset);
                Require(buffer.Locate(offset) == location && buffer.OffsetAt(location.Line, location.Column) == offset, "edited mapping");
                var count = Math.Min(23, text.Length - offset);
                Require(buffer.Range(offset, count) == text.Substring(offset, count), "range read");
                if (step % 50 == 0) foreach (var snapshot in snapshots) Require(buffer.SnapshotText(snapshot.Snapshot) == snapshot.Text, "snapshot changed");
                checks++;
            }
            for (var i = history.Count - 2; i >= 0; i--) { Require(buffer.Undo(), "missing undo"); Check(buffer, history[i]); checks++; }
            Require(!buffer.Undo(), "extra undo");
            for (var i = 1; i < history.Count; i++) { Require(buffer.Redo(), "missing redo"); Check(buffer, history[i]); checks++; }
            buffer.ClearHistory(); Require(!buffer.Undo() && !buffer.Redo(), "history not discarded");
        }
        var utf8 = new SumTreeBuffer("a🙂b", true);
        ExpectArgument(() => utf8.Replace(2, 0, "x"));
        ExpectArgument(() => utf8.Replace(1, 1, ""));
        Require(utf8.Text() == "a🙂b", "rejected UTF-8 edit changed root");
        foreach (var factory in Factories.Take(3)) { var value = factory.Create("a\ud800b"); Require(value.Text() == "a\ud800b", "UTF-16 code units changed"); }
        try { _ = new SumTreeBuffer("a\ud800b", true); throw new InvalidOperationException("invalid UTF-8 source accepted"); }
        catch (EncoderFallbackException) { checks++; }
        var retained = new PieceTreeBuffer("abcdef");
        retained.Replace(2, 0, "X"); retained.Replace(2, 1, ""); retained.ClearHistory();
        Require(retained.Structure.Pieces == 1 && retained.Text() == "abcdef", "piece boundary did not coalesce");
        var beforeCompact = retained.OwnedPayloadBytes;
        retained.CompactAfterDiscardingHistory();
        Require(beforeCompact == 14 && retained.OwnedPayloadBytes == 12, "append-only ownership accounting");
        using var output = new MemoryStream();
        foreach (var factory in Factories)
        {
            const string valid = "🙂Кириллица é 漢字\nآخر\n";
            var buffer = factory.Create(valid); output.SetLength(0); buffer.WriteUtf8(output);
            Require(output.ToArray().AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(valid)), "UTF-8 save bytes");
            var adapted = buffer.Adapt(); Require(adapted.Text == valid, "AvaloniaEdit adapter"); checks++;
        }
        Mapped(Path.Combine(directory, "mmap"));
        var arena = new ArenaSnapshot(new SumTreeBuffer("🙂a\n" + new string('x',3000)));
        var changedArena = arena.CopyAndEdit(3,'b');
        Span<char> arenaCharacter=stackalloc char[1];arena.CopyTo(3,arenaCharacter);Require(arenaCharacter[0]=='\n',"arena snapshot mutated");
        changedArena.CopyTo(3,arenaCharacter);Require(arenaCharacter[0]=='b' && changedArena.Locate(4)==new Location(0,4),"arena summary update");
        foreach(var sample in new[]{"ASCII", "Кириллица", "漢字中文", "🙂🚀", "e\u0301"})
            Console.WriteLine($"payload\t{Convert.ToHexString(Encoding.UTF8.GetBytes(sample))}\tutf16={sample.Length*2}\tutf8={Encoding.UTF8.GetByteCount(sample)}");
        Console.WriteLine($"verified\tbuffer-checks={checks}\tUTF16/UTF8/snapshots/3000-edits/Undo/Redo/line-map/CRLF/chunks/EOF/coalescing/save/adapter");
    }
    private static void Check(IBuffer buffer, string expected)
    {
        Require(buffer.Length == expected.Length && buffer.Text() == expected, buffer.Name + " text");
        if (buffer.Aggregates is { } sum) Require(sum == Summary.From(expected), buffer.Name + " aggregate");
    }
    private static void ExpectArgument(Action action)
    { try { action(); } catch (ArgumentException) { return; } throw new InvalidOperationException("Expected UTF-8 boundary rejection"); }
    private static int Boundary(string text, int offset) => offset > 0 && offset < text.Length && char.IsHighSurrogate(text[offset - 1]) && char.IsLowSurrogate(text[offset]) ? offset - 1 : offset;
    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    private static Location Locate(string text, int offset)
    {
        var line = 0; var column = 0;
        foreach (var ch in text.AsSpan(0, offset)) { if (ch == '\n') { line++; column = 0; } else column++; }
        return new(line, column);
    }

    internal static void Run(string sizes, int pairs)
    {
        if (pairs < 2) throw new ArgumentOutOfRangeException(nameof(pairs));
        Console.WriteLine($"runtime\t{RuntimeInformation.FrameworkDescription}\t{RuntimeInformation.OSDescription}\tdynamic={RuntimeFeature.IsDynamicCodeSupported}");
        Console.WriteLine("sample\tcomparison\tscenario\tsizeMiB\tdistribution\tvariant\tpair\torder\tms\tallocated\tgen0\tgen1\tgen2\tchecksum");
        foreach (var size in sizes.Split(',').Select(int.Parse))
        {
            if (size is < 1 or > 40) throw new ArgumentOutOfRangeException(nameof(sizes));
            foreach (var lines in new[] { true, false })
            {
                var text = Fixture(size, lines); var distribution = lines ? "lines" : "single";
                Console.WriteLine($"fixture\t{size}\t{distribution}\tchars={text.Length}\tsha256={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))}");
                var random = new Random(160); var positions = Enumerable.Range(0, 10000).Select(_ => random.Next(text.Length - 8)).ToArray();
                foreach (var factory in Factories.Skip(1))
                {
                    Pair("open-index", () => { var b = Factories[0].Create(text); return (b, (long)b.Length); }, () => { var b = factory.Create(text); return (b, (long)b.Length); });
                    IBuffer? baseline = null, candidate = null;
                    PairAction("seek10000", b => { long result = 0; Span<char> chars = stackalloc char[8]; foreach(var at in positions) { b.CopyTo(at, chars); foreach(var ch in chars) result += ch; } return result; });
                    PairAction("map10000", b => { long result=0; foreach(var at in positions) { var p=b.Locate(at); result+=p.Line+p.Column+b.OffsetAt(p.Line,p.Column); } return result; });
                    PairAction("snapshots1000", b => { var snapshots = new object[1000]; for(var i=0;i<snapshots.Length;i++)snapshots[i]=b.Snapshot(); GC.KeepAlive(snapshots);return snapshots.Length; });
                    PairAction("replace10000", b => { for(var i=0;i<positions.Length;i++)b.Replace(positions[i],1,(i%2==0?"x":"y"));return b.Length; });
                    PairAction("local10000", b => { for(var i=0;i<10000;i++)b.Replace(text.Length/2+i%128,1,(i%2==0?"x":"y"));return b.Length; });
                    PairAction("insert-delete10000", b => { for(var i=0;i<5000;i++){b.Replace(positions[i],0,"X");b.Replace(positions[i],1,"");}return b.Length; });
                    PairAction("undo-redo1000", b => { for(var i=0;i<500;i++)b.Undo();for(var i=0;i<500;i++)b.Redo();return b.Length; }, prepareEdits: true);
                    PairAction("save-utf8", b => b is SumTreeBuffer sum ? sum.WriteDirectUtf8(Stream.Null) : b.WriteUtf8(Stream.Null));
                    Pair("open-and-adapt", () => { var b = (AvaloniaBuffer)Factories[0].Create(text);return (b,(long)b.Document.TextLength); }, () => { var b=factory.Create(text);var document=b.Adapt();GC.KeepAlive(document);return(b,(long)document.TextLength); });
                    var probe = factory.Create(text); probe.Replace(text.Length/2,0,"X"); probe.Replace(text.Length/2,1,""); probe.ClearHistory();
                    Console.WriteLine($"structure\t{size}\t{distribution}\t{factory.Name}\tnodes={probe.Structure.Nodes}\theight={probe.Structure.Height}\tpieces={probe.Structure.Pieces}\townedPayload={probe.OwnedPayloadBytes}");

                    void PairAction(string scenario, Func<IBuffer,long> action, bool prepareEdits=false)
                    {
                        Pair(scenario, () => (baseline!,action(baseline!)), () => (candidate!,action(candidate!)), () =>
                        {
                            baseline=Factories[0].Create(text);candidate=factory.Create(text);
                            if(prepareEdits)for(var i=0;i<500;i++){baseline.Replace(positions[i],1,"x");candidate.Replace(positions[i],1,"x");}
                        });
                    }
                    void Pair(string scenario, Func<(IBuffer Buffer,long Checksum)> before, Func<(IBuffer Buffer,long Checksum)> after, Action? prepare=null)
                    {
                        prepare?.Invoke();var reference=before();prepare?.Invoke();var warm=after();
                        Require(reference.Checksum==warm.Checksum, scenario+" warm checksum");
                        var expectedDigest = Digest(reference.Buffer);Require(expectedDigest==Digest(warm.Buffer),scenario+" warm text");
                        for(var pair=1;pair<=pairs;pair++)
                        {
                            if(pair%2==1){Sample(false,1);Sample(true,2);}else{Sample(true,1);Sample(false,2);}
                            void Sample(bool useCandidate,int order)
                            {
                                prepare?.Invoke();GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
                                var gen0=GC.CollectionCount(0);var gen1=GC.CollectionCount(1);var gen2=GC.CollectionCount(2);
                                var allocated=GC.GetAllocatedBytesForCurrentThread();var start=Stopwatch.GetTimestamp();
                                var result=(useCandidate?after:before)();var ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                                var bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
                                var collections0=GC.CollectionCount(0)-gen0;var collections1=GC.CollectionCount(1)-gen1;var collections2=GC.CollectionCount(2)-gen2;
                                Require(result.Checksum==reference.Checksum && Digest(result.Buffer)==expectedDigest,scenario+" result");
                                Console.WriteLine(FormattableString.Invariant($"sample\t{factory.Name}\t{scenario}\t{size}\t{distribution}\t{(useCandidate?factory.Name:"rope")}\t{pair}\t{order}\t{ms:F6}\t{bytes}\t{collections0}\t{collections1}\t{collections2}\t{result.Checksum}"));
                            }
                        }
                    }
                }
            }
        }
    }
    internal static void OneOpen(string variant, int size, bool lines,bool adapt=false)
    {
        var factory = Factories.Single(x=>x.Name==variant);var text=Fixture(size,lines);
        GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        var sampler=new PeakSampler();
        var bytes=GC.GetAllocatedBytesForCurrentThread();var time=Stopwatch.GetTimestamp();var buffer=factory.Create(text);
        var document=adapt ? (buffer is AvaloniaBuffer baseline?baseline.Document:buffer.Adapt()):null;
        var elapsed=Stopwatch.GetElapsedTime(time).TotalMilliseconds;var allocated=GC.GetAllocatedBytesForCurrentThread()-bytes;
        sampler.Dispose();
        using var process=Process.GetCurrentProcess();process.Refresh();
        Console.WriteLine(FormattableString.Invariant($"open-process\t{(adapt?"open-and-adapt":"open-index")}\t{variant}\t{size}\t{(lines?"lines":"single")}\t{elapsed:F6}\t{allocated}\t{process.PrivateMemorySize64}\t{process.PeakWorkingSet64}\t{buffer.OwnedPayloadBytes}\t{buffer.Structure.Nodes}\t{buffer.Structure.Height}\t{sampler.PrivateBytes}\t{sampler.WorkingSetBytes}\t{sampler.Samples}"));
        Require(Digest(buffer)==Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))),"open digest");GC.KeepAlive(buffer);GC.KeepAlive(document);
    }
    internal static void Retention(string variant, int size,string fixtureKind="repeated")
    {
        if(fixtureKind is not("repeated" or "unique"))throw new ArgumentException("retention fixture must be repeated or unique");
        var buffer=Factories.Single(x=>x.Name==variant).Create(Fixture(size,true));
        var inserted=new string('X',1024);var at=buffer.Length/2;
        for(var i=0;i<5000;i++)
        {
            if(fixtureKind=="unique")inserted=i.ToString("D8",System.Globalization.CultureInfo.InvariantCulture)+new string('X',1016);
            buffer.Replace(at,0,inserted);buffer.Replace(at,inserted.Length,"");
        }
        Report("history-kept");buffer.ClearHistory();Report("history-cleared");
        if(buffer is PieceTreeBuffer piece){piece.CompactAfterDiscardingHistory();Report("compacted");}
        GC.KeepAlive(buffer);
        void Report(string phase)
        {
            GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();using var process=Process.GetCurrentProcess();process.Refresh();
            Console.WriteLine($"retention\t{fixtureKind}\t{variant}\t{size}\t{phase}\twhole-process-gc-live={GC.GetTotalMemory(false)}\tprivate={process.PrivateMemorySize64}\tws={process.WorkingSet64}\tpayload-counter={buffer.OwnedPayloadBytes}\tnodes={buffer.Structure.Nodes}\theight={buffer.Structure.Height}\tpieces={buffer.Structure.Pieces}");
        }
    }
    internal static void Arena(string sizes,int pairs)
    {
        Console.WriteLine("arena\tscenario\tsizeMiB\tdistribution\tvariant\tpair\torder\tms\tallocated\tchecksum");
        foreach(var size in sizes.Split(',').Select(int.Parse))foreach(var lines in new[]{true,false})
        {
            var text=Fixture(size,lines);var tree=new SumTreeBuffer(text);var arena=new ArenaSnapshot(tree);
            var random=new Random(160);var positions=Enumerable.Range(0,10000).Select(_=>random.Next(text.Length)).ToArray();
            Console.WriteLine($"arena-footprint\t{size}\t{(lines?"lines":"single")}\tarray-payload={arena.ArrayPayloadBytes}\tentries={arena.Entries}\tmanaged-tree-nodes={tree.Structure.Nodes}\tmanaged-text-payload={tree.OwnedPayloadBytes}");
            Pair("map10000",()=>{long sum=0;foreach(var at in positions){var p=tree.Locate(at);sum+=p.Line+p.Column;}return sum;},()=>{long sum=0;foreach(var at in positions){var p=arena.Locate(at);sum+=p.Line+p.Column;}return sum;});
            Pair("copy-edit10",()=>{for(var i=0;i<10;i++)tree.Replace(positions[i],1,"x");return tree.Length;},()=>{for(var i=0;i<10;i++)arena=arena.CopyAndEdit(positions[i],'x');return arena.Length;});
            void Pair(string scenario,Func<long> nodeAction,Func<long> arenaAction)
            {
                var expected=nodeAction();Require(arenaAction()==expected,"arena warm");
                for(var pair=1;pair<=pairs;pair++)
                {
                    if(pair%2==1){Sample(false,1);Sample(true,2);}else{Sample(true,1);Sample(false,2);}
                    void Sample(bool array,int order)
                    {
                        tree=new SumTreeBuffer(text);arena=new ArenaSnapshot(tree);GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
                        var bytes=GC.GetAllocatedBytesForCurrentThread();var time=Stopwatch.GetTimestamp();var result=(array?arenaAction:nodeAction)();
                        var elapsed=Stopwatch.GetElapsedTime(time).TotalMilliseconds;var allocated=GC.GetAllocatedBytesForCurrentThread()-bytes;
                        Require(result==expected,"arena checksum");
                        Console.WriteLine(FormattableString.Invariant($"arena\t{scenario}\t{size}\t{(lines?"lines":"single")}\t{(array?"array":"nodes")}\t{pair}\t{order}\t{elapsed:F6}\t{allocated}\t{result}"));
                    }
                }
            }
        }
    }
    private static string Fixture(int size, bool lines)
    {
        var count=checked(size*1024*1024);
        return lines ? string.Concat(Enumerable.Repeat("a id=123 status=INFO abcdefghijklmnopqrstuvwxyz 0123456789".PadRight(127,'x')+"\n",count/128)) : new string('a',count);
    }
    private static string Digest(IBuffer buffer)
    {
        using var stream=new HashStream();buffer.WriteUtf8(stream);return stream.Finish();
    }
    private sealed class HashStream : Stream
    {
        private readonly IncrementalHash _hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public string Finish()=>Convert.ToHexString(_hash.GetHashAndReset());
        public override void Write(ReadOnlySpan<byte> bytes)=>_hash.AppendData(bytes);
        public override void Write(byte[] bytes,int offset,int count)=>Write(bytes.AsSpan(offset,count));
        protected override void Dispose(bool disposing){if(disposing)_hash.Dispose();base.Dispose(disposing);}
        public override bool CanRead=>false;public override bool CanSeek=>false;public override bool CanWrite=>true;
        public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override void Flush(){}public override int Read(byte[] b,int o,int c)=>throw new NotSupportedException();
        public override long Seek(long o,SeekOrigin s)=>throw new NotSupportedException();public override void SetLength(long n)=>throw new NotSupportedException();
    }
    internal static void Mapped(string directory)
    {
        Directory.CreateDirectory(directory);var path=Path.Combine(directory,"live.txt");var rotated=Path.Combine(directory,"rotated.txt");var copy=Path.Combine(directory,"snapshot.txt");
        File.WriteAllBytes(path,"before"u8.ToArray());
        try
        {
            using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            using(var mapped=MemoryMappedFile.CreateFromFile(file,null,0,MemoryMappedFileAccess.Read,HandleInheritability.None,true))
            using(var view=mapped.CreateViewAccessor(0,0,MemoryMappedFileAccess.Read))
            {
                var initial=view.ReadByte(0);
                using(var writer=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete)){writer.WriteByte((byte)'A');writer.Flush(true);}
                Require(view.ReadByte(0)!=(byte)initial && view.ReadByte(0)==(byte)'A',"mapped live write visibility");
                var renamed=false;
                try{File.Move(path,rotated);File.WriteAllText(path,"new---");renamed=true;Require(view.ReadByte(0)==(byte)'A',"rotation changed mapped object");}
                catch(IOException error){Console.WriteLine($"mmap-rotation\tblocked\thresult={error.HResult}");}
                if(renamed)Console.WriteLine("mmap-rotation\told-view-kept/old-handle-new-path-differ");
            }
            File.Copy(path,copy,true);
            using(var file=new FileStream(copy,FileMode.Open,FileAccess.Read,FileShare.Read))
            using(var mapped=MemoryMappedFile.CreateFromFile(file,null,0,MemoryMappedFileAccess.Read,HandleInheritability.None,true))
            using(var view=mapped.CreateViewAccessor(0,0,MemoryMappedFileAccess.Read))
            {
                var before=view.ReadByte(0);File.WriteAllText(path,"other!");Require(view.ReadByte(0)==before,"private mapped copy changed");
                var denied=false;try{using var writer=new FileStream(copy,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);}catch(IOException){denied=true;}
                Require(denied,"private copy permitted an external writer");
            }
            Console.WriteLine("verified\tmmap=live-mutable/private-copy-stable/rotation/handle-lifetime");
            var staged=Path.Combine(directory,"staged.txt");
            var original=Encoding.UTF8.GetBytes("🙂 private snapshot\n");File.WriteAllBytes(path,original);
            using(var snapshot=MappedSnapshot.Create(path,staged,CancellationToken.None))
            {
                File.WriteAllText(path,"changed source");using var saved=new MemoryStream();snapshot.WriteTo(saved);
                Require(saved.ToArray().AsSpan().SequenceEqual(original),"mapped snapshot save");
                Require(snapshot.ReadAt(0)==original[0],"mapped snapshot seek");
                var denied=false;try{using var writer=new FileStream(staged,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);}catch(IOException){denied=true;}
                Require(denied,"mapped snapshot did not deny writers");
            }
            Require(!File.Exists(staged),"mapped snapshot file retained");
            File.WriteAllBytes(path,new byte[200000]);using var cancellation=new CancellationTokenSource();
            try{using var unexpected=MappedSnapshot.Create(path,staged,cancellation.Token,()=>cancellation.Cancel());throw new InvalidOperationException("mapping ignored cancellation");}
            catch(OperationCanceledException){Require(!File.Exists(staged),"cancelled copy retained");}
            var unavailable=Path.Combine(path,"invalid-child");
            try{using var unexpected=MappedSnapshot.Create(path,unavailable,CancellationToken.None);throw new InvalidOperationException("unavailable temporary location accepted");}
            catch(IOException){Require(File.Exists(path),"source deleted after temporary failure");}
            using(var externalWriter=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete))
            {
                try{using var unexpected=MappedSnapshot.Create(path,staged,CancellationToken.None);throw new InvalidOperationException("incompatible source writer accepted");}
                catch(IOException){Require(!File.Exists(staged),"failed copy retained");}
            }
            Console.WriteLine("verified\tmmap=bounded-copy/cancel-cleanup/temporary-failure/save-bytes/source-writer-policy");
        }
        finally{foreach(var name in new[]{path,rotated,copy})File.Delete(name);}
    }
    private static void Require(bool condition,string label){if(!condition)throw new InvalidOperationException(label);}
}

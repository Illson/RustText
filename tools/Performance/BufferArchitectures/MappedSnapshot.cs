using System.Buffers;
using System.IO.MemoryMappedFiles;

namespace RustText.Performance.Buffers;

// Laboratory snapshot: deny source writers while copying, then own a private temporary file.
// This costs a complete disk copy and cannot attach to a source already opened incompatibly.
internal sealed class MappedSnapshot : IDisposable
{
    private readonly string _path;
    private readonly FileStream _file;
    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewStream _view;
    private MappedSnapshot(string path)
    {
        _path=path;_file=new(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try{_mapping=MemoryMappedFile.CreateFromFile(_file,null,0,MemoryMappedFileAccess.Read,HandleInheritability.None,true);_view=_mapping.CreateViewStream(0,_file.Length,MemoryMappedFileAccess.Read);}
        catch{_file.Dispose();throw;}
    }
    internal static MappedSnapshot Create(string source,string temporary,CancellationToken token,Action? copiedChunk=null)
    {
        var created=false;
        try
        {
            token.ThrowIfCancellationRequested();
            using(var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read))
            using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                created=true;var buffer=ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    while(true){token.ThrowIfCancellationRequested();var count=input.Read(buffer);if(count==0)break;output.Write(buffer,0,count);copiedChunk?.Invoke();}
                    token.ThrowIfCancellationRequested();output.Flush(true);
                }
                finally{ArrayPool<byte>.Shared.Return(buffer,true);}
            }
            token.ThrowIfCancellationRequested();return new(temporary);
        }
        catch{if(created)File.Delete(temporary);throw;}
    }
    internal long WriteTo(Stream output){_view.Position=0;_view.CopyTo(output,65536);return _view.Length;}
    internal byte ReadAt(long offset){_view.Position=offset;var value=_view.ReadByte();if(value<0)throw new EndOfStreamException();return(byte)value;}
    public void Dispose(){_view.Dispose();_mapping.Dispose();_file.Dispose();File.Delete(_path);}
}

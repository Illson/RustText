using System.Diagnostics;

namespace RustText.Performance.Buffers;

internal sealed class PeakSampler : IDisposable
{
    private readonly Process _process=Process.GetCurrentProcess();
    private readonly ManualResetEventSlim _started=new();
    private readonly Thread _thread;
    private volatile bool _stop;
    internal long PrivateBytes, WorkingSetBytes;
    internal int Samples;
    internal PeakSampler()
    {
        _thread=new Thread(()=>
        {
            do
            {
                Sample();
                _started.Set();if(!_stop)Thread.Sleep(2);
            }while(!_stop);
        }){IsBackground=true,Name="buffer-private-bytes-sampler"};
        _thread.Start();_started.Wait();
    }
    private void Sample(){_process.Refresh();PrivateBytes=Math.Max(PrivateBytes,_process.PrivateMemorySize64);WorkingSetBytes=Math.Max(WorkingSetBytes,_process.WorkingSet64);Samples++;}
    public void Dispose(){_stop=true;_thread.Join();Sample();_process.Dispose();_started.Dispose();}
}

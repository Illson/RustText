using RustText.Performance.Buffers;

try
{
    if (args.Length == 0) throw new ArgumentException("verify <new temp directory> | run [sizes MiB CSV] [pairs] | mmap <new temp directory> | one-open <variant> <size> <lines|single> | retention <variant> <size> | arena [sizes MiB CSV] [pairs]");
    switch (args[0])
    {
    case "verify": BufferExperiments.Verify(args[1]); break;
    case "run": BufferExperiments.Run(args.Length > 1 ? args[1] : "1,40", args.Length > 2 ? int.Parse(args[2]) : 6); break;
    case "mmap": BufferExperiments.Mapped(args[1]); break;
    case "one-open": BufferExperiments.OneOpen(args[1], int.Parse(args[2]), args[3] == "lines",args.Length>4 && args[4]=="adapt"); break;
    case "retention": BufferExperiments.Retention(args[1],int.Parse(args[2]),args.Length>3?args[3]:"repeated");break;
    case "arena": BufferExperiments.Arena(args.Length>1?args[1]:"1,40",args.Length>2?int.Parse(args[2]):6);break;
    default: throw new ArgumentException("Unknown laboratory command");
    }
}
catch(Exception error){Console.Error.WriteLine(error);Environment.ExitCode=1;}

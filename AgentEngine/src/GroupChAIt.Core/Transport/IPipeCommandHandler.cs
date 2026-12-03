namespace GroupChAIt.Core.Transport;

public interface IPipeCommandHandler
{
  ValueTask<PipeCommandResult> HandleAsync(
    PipeConnectionInfo connection,
    PipeCommand command,
    CancellationToken cancellationToken);
}

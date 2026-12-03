namespace GroupChAIt.Core.Transport;

public interface IPipeConnectionObserver
{
  void OnConnected(PipeConnectionInfo connection);

  void OnDisconnected(PipeConnectionInfo connection);
}

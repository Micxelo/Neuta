using Neuta.Protocol;

namespace Neuta.Agent;

internal sealed class AgentException : Exception
{
    public AgentException(string code, string message, string? stage = null)
        : this(new ProtocolError(code, message, stage)) { }

    public AgentException(ProtocolError error) : base(error.Message) => Error = error;

    public ProtocolError Error { get; }
}

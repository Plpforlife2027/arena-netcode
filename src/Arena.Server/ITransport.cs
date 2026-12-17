namespace Arena.Server;

public enum Delivery
{
    /// <summary>Always arrives, in order. For rare, important messages.</summary>
    Reliable,

    /// <summary>May be lost; older packets are dropped if a newer one arrived first. For world updates.</summary>
    LatestOnly,
}

/// <summary>
/// What the game server needs from the network. The real one wraps
/// LiteNetLib; tests use a fake, so game logic is tested without sockets.
/// </summary>
public interface ITransport
{
    void Send(int connectionId, byte[] data, Delivery delivery);

    /// <summary>Closes a connection, optionally sending a final message with the disconnect.</summary>
    void Disconnect(int connectionId, byte[]? farewell = null);
}

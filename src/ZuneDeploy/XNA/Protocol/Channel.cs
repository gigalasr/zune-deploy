using ZuneDeploy.Transport;

namespace ZuneDeploy.XNA.Protocol;


public class Channel : IDisposable {

    private static readonly RemoteProcedure _createChannel = new(
        "CreateChannel",
        [new Parameter("ChannelId", ParameterType.Guid)]
    );

    private Schema _schema = null!;
    private ServiceStream _stream = null!;
    private bool _disposed = false;

    public event EventHandler<ushort>? OnBytesWritten;

    public Channel() { }

    internal static async Task<T> OpenAsync<T>(Client client, Guid channelId) where T : Channel, new() {
        int serviceIdTag = -1;

        using (ServiceStream stream = await client.ConnectToServiceAsync(Service.ChannelBroker)) {
            Request.WriteToStream(stream, _createChannel, channelId);
            serviceIdTag = await Response.ReadFromStreamAsync<int>(stream);
        }

        string serviceId = Service.XnaChannel(serviceIdTag);
        var channel = new T { _stream = await client.ConnectToServiceAsync(serviceId) };
        channel._schema = await Schema.ReadFromStreamAsync(channel._stream);

        channel._stream.OnBytesWritten += (_, bytes) => {
            channel.OnBytesWritten?.Invoke(null, bytes);
        };
        return channel;
    }

    public override string ToString() {
        return _schema.ToString();
    }

    public void Dispose() {
        if (_disposed) {
            return;
        }

        _disposed = true;
        _stream?.Dispose();
        GC.SuppressFinalize(this);
    }

    ~Channel() {
        Dispose();
    }

    protected async Task<T> InvokeAsync<T>(string name, params object[] arguments) {
        return (T)await InvokeAsync(name, arguments);
    }

    protected async Task<object> InvokeAsync(string name, params object[] arguments) {
        ArgumentNullException.ThrowIfNull(arguments);
        RemoteProcedure definition = _schema.GetDefinition(name);

        if (arguments.Length != definition.Parameters.Count) {
            throw new ArgumentException($"Invalid number of argumnets for '{name}'", "arguments");
        }

        Request.WriteToStream(_stream, definition, arguments);
        var response = await Response.ReadFromStreamAsync(_stream);
        while (response.IsDataStreamRequest) {
            int id = Convert.ToUInt16(response.Value) - 1;

            var stream = arguments[id];
            if (stream is not Stream) {
                throw new Exception($"Parameter at index id={id} is not a stream");
            }

            Request.WriteDataStreamToStream(_stream, (Stream)stream);
            response = await Response.ReadFromStreamAsync(_stream);
        }

        return response.Value;
    }
}

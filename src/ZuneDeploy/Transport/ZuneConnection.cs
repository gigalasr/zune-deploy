using ZuneDeploy.Transport.Mtpz;
using ZuneDeploy.Transport.Ptp;
using ZuneDeploy.Transport.Usb;

namespace ZuneDeploy.Transport;

/// <summary>
/// Connection to Zune with XNA session
/// </summary>
internal sealed class ZuneConnection {
    private readonly ITransport _transport;
    private readonly PtpSession _ptp;
    private DeviceInfo? _deviceInfo;
    private bool _trustedApp;

    private ZuneConnection(ITransport transport) {
        _transport = transport;
        _ptp = new PtpSession(transport);
    }

    public byte DeviceFamily { get; private set; }

    public static async Task<ZuneConnection> OpenAsync() {
        ITransport transport;
        try {
            // Try Zune HD
            transport = await OpenTransportAsync(0x045E, 0x063E);
        } catch (TransportNoDeviceException) {
            // SD?
            transport = await OpenTransportAsync(0x045E, 0x0710);
        }

        var zune = new ZuneConnection(transport);
        try {
            await zune.ConnectAsync();
        } catch {
            await zune.CloseAsync();
            throw;
        }
        return zune;
    }

    private static async Task<ITransport> OpenTransportAsync(ushort vendorId, ushort productId) {
        if (OperatingSystem.IsBrowser()) {
            return await WebUsbTransport.OpenAsync(vendorId, productId);
        } else if (OperatingSystem.IsWindows()) {
            return WinUsbTransport.Open(vendorId, productId);
        } else {
            return AftlTransport.Open(vendorId, productId);
        }
    }

    private async Task ConnectAsync() {
        await _ptp.RunTransactionAsync(0x1002, parameters: [1]); // OpenSession

        var deviceInfo = await _ptp.RunTransactionAsync(0x1001); // GetDeviceInfo
        if (!deviceInfo.Ok) {
            throw new TransportConnectionFailedException();
        }
        _deviceInfo = DeviceInfo.Parse(deviceInfo.Data);

        var identification = await _ptp.RunTransactionAsync(0x1015, parameters: [0xD21A]); // GetDevicePropValue
        DeviceFamily = identification.Data[3];

        // Fail if session not authenticated
        if ((await _ptp.RunTransactionAsync(0x9220)).Ok) { // XNAOpenSession
            return;
        }
        await AuthenticateAsync();
    }

    private async Task AuthenticateAsync() {
        ushort[] mtpzOperations = [0x9212, 0x9213, 0x9214, 0x9215, 0x9216];
        if (!mtpzOperations.All(_deviceInfo!.Operations.Contains)) {
            throw new TransportHandshakeFailedException();
        }
        var keys = new ZuneMtpz();

        if (_deviceInfo.DeviceProperties.Contains(0xD406)) {
            const string initiator = "zune-deploy - MTPZClassDriver";
            var value = new byte[1 + (initiator.Length + 1) * 2];
            value[0] = (byte)(initiator.Length + 1);
            System.Text.Encoding.Unicode.GetBytes(initiator, 0, initiator.Length, value, 1);
            await _ptp.RunTransactionAsync(0x1016, [0xD406], value); // SetDevicePropValue
        }

        await _ptp.RunTransactionAsync(0x9216); // EndTrustedAppSession
        _trustedApp = true;

        var certificate = MtpzCrypto.GenerateCertificateMessage(keys);
        if (!(await _ptp.RunTransactionAsync(0x9212, dataOut: certificate.Message)).Ok) {
            throw new TransportHandshakeFailedException();
        }
        var response = await _ptp.RunTransactionAsync(0x9213); // GetWMDRMPDAppResponse
        if (!response.Ok) {
            throw new TransportHandshakeFailedException();
        }
        var cmacKey = MtpzCrypto.VerifyResponse(keys, response.Data, certificate.Challenge);
        if (!(await _ptp.RunTransactionAsync(0x9212, dataOut: MtpzCrypto.SignResponse(cmacKey))).Ok) {
            throw new TransportHandshakeFailedException();
        }

        await _ptp.RunTransactionAsync(0x1005, parameters: [0x10001]); // GetStorageInfo
        if (!(await _ptp.RunTransactionAsync(0x9220, parameters: MtpzCrypto.SignSessionRequest(cmacKey))).Ok) { // XNAOpenSession
            throw new TransportHandshakeFailedException();
        }
    }

    public async Task<int> PollDataAsync(byte[] buffer) {
        var response = await _ptp.RunTransactionAsync(0x9223); // XNAReceiveData
        if (!response.Ok) {
            throw new TransportReadFailedException();
        }
        if (response.Data.Length == 0) {
            return 0;
        }
        if (buffer.Length < response.Data.Length) {
            throw new TransportBufferTooSmallException();
        }
        response.Data.CopyTo(buffer, 0);
        return response.Data.Length;
    }

    public async Task SendDataAsync(byte[] data) {
        if (!(await _ptp.RunTransactionAsync(0x9222, dataOut: data)).Ok) { // XNASendData
            throw new TransportSendFailedException();
        }
    }

    public async Task CloseAsync() {
        ushort[] operations = _trustedApp ? [0x9221, 0x9215, 0x9216, 0x1003] : [0x9221, 0x1003];
        foreach (var operation in operations) {
            try {
                await _ptp.RunTransactionAsync(operation);
            } catch {
                // Ignore I guess?
            }
        }
        _transport.Dispose();
    }
}

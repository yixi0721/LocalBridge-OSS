using System.Runtime.InteropServices;
using LocalBridge.Windows.Connection;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace LocalBridge.Windows;

internal static class WindowsCompanionBeacon
{
    public static ICompanionBeaconPublisher Create() => new Publisher();

    private static CompanionFailureReason MapError(BluetoothError error, CompanionFailureReason fallback) => error switch
    {
        BluetoothError.RadioNotAvailable or BluetoothError.DisabledByUser => CompanionFailureReason.BluetoothOff,
        BluetoothError.DisabledByPolicy or BluetoothError.ConsentRequired => CompanionFailureReason.AccessDenied,
        BluetoothError.NotSupported or BluetoothError.TransportNotSupported => CompanionFailureReason.BluetoothUnavailable,
        _ => fallback,
    };

    private static bool IsPlatformFailure(Exception error) =>
        error is COMException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException;

    private sealed class Publisher : ICompanionBeaconPublisher
    {
        public async Task<ICompanionBeacon> StartAsync(CompanionProof proof, CancellationToken cancellation)
        {
            var stage = CompanionFailureReason.BluetoothUnavailable;
            try
            {
                var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(cancellation).ConfigureAwait(false);
                if (adapter is not { IsLowEnergySupported: true, IsPeripheralRoleSupported: true })
                    throw new CompanionBeaconException(stage);

                stage = CompanionFailureReason.ServiceCreationFailed;
                var provider = await GattServiceProvider.CreateAsync(proof.Service).AsTask(cancellation).ConfigureAwait(false);
                if (provider.Error != BluetoothError.Success || provider.ServiceProvider is null)
                    throw new CompanionBeaconException(MapError(provider.Error, stage));

                var service = provider.ServiceProvider.Service;
                var challenge = await service.CreateCharacteristicAsync(CompanionWire.Challenge, new()
                    { CharacteristicProperties = GattCharacteristicProperties.Write, WriteProtectionLevel = GattProtectionLevel.Plain })
                    .AsTask(cancellation).ConfigureAwait(false);
                if (challenge.Error != BluetoothError.Success || challenge.Characteristic is null)
                    throw new CompanionBeaconException(MapError(challenge.Error, stage));

                var response = await service.CreateCharacteristicAsync(CompanionWire.Response, new()
                    { CharacteristicProperties = GattCharacteristicProperties.Read, ReadProtectionLevel = GattProtectionLevel.Plain })
                    .AsTask(cancellation).ConfigureAwait(false);
                if (response.Error != BluetoothError.Success || response.Characteristic is null)
                    throw new CompanionBeaconException(MapError(response.Error, stage));

                stage = CompanionFailureReason.AdvertisingFailed;
                var beacon = new Beacon(provider.ServiceProvider, challenge.Characteristic, response.Characteristic, proof);
                try
                {
                    await beacon.StartAsync(cancellation).ConfigureAwait(false);
                    return beacon;
                }
                catch
                {
                    await beacon.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            catch (Exception error) when (IsPlatformFailure(error))
            {
                var failure = error switch
                {
                    UnauthorizedAccessException or { HResult: unchecked((int)0x80070005) } => CompanionFailureReason.AccessDenied,
                    NotSupportedException or { HResult: unchecked((int)0x80070032) } => CompanionFailureReason.BluetoothUnavailable,
                    _ => stage,
                };
                throw new CompanionBeaconException(failure);
            }
        }
    }

    private sealed class Beacon(GattServiceProvider provider, GattLocalCharacteristic challenge,
        GattLocalCharacteristic response, CompanionProof proof) : ICompanionBeacon
    {
        private static readonly TimeSpan StopLimit = TimeSpan.FromMilliseconds(1500);
        private readonly object _stateGate = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _nativeStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CompanionAdvertisingLifecycle? _lifecycle;
        private int _disposing;
        public Task Stopped => _stopped.Task;

        public async Task StartAsync(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var lifecycle = new CompanionAdvertisingLifecycle(cancellation);
            lock (_stateGate) _lifecycle = lifecycle;
            provider.AdvertisementStatusChanged += StatusChanged;
            challenge.WriteRequested += ChallengeWritten;
            response.ReadRequested += ResponseRead;
            cancellation.ThrowIfCancellationRequested();
            provider.StartAdvertising(new() { IsConnectable = true, IsDiscoverable = true });
            var immediate = provider.AdvertisementStatus;
            if (immediate is GattServiceProviderAdvertisementStatus.Started or GattServiceProviderAdvertisementStatus.StartedWithoutAllAdvertisementData)
                ObserveNativeStatus(immediate, BluetoothError.Success);
            try
            {
                await _started.Task.WaitAsync(CompanionAdvertisingLifecycle.StartupLimit, cancellation).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                cancellation.ThrowIfCancellationRequested();
                lock (_stateGate)
                {
                    Apply(lifecycle.ExpireStartup());
                    if (!_started.Task.IsCompleted)
                    {
                        lifecycle.End();
                        _started.TrySetException(new CompanionBeaconException(CompanionFailureReason.AdvertisingFailed));
                    }
                }
                cancellation.ThrowIfCancellationRequested();
                await _started.Task.ConfigureAwait(false);
            }
            cancellation.ThrowIfCancellationRequested();
        }

        private void StatusChanged(GattServiceProvider _, GattServiceProviderAdvertisementStatusChangedEventArgs args)
        {
            if (Volatile.Read(ref _disposing) != 0)
            {
                if (args.Status == GattServiceProviderAdvertisementStatus.Stopped) _nativeStopped.TrySetResult();
                return;
            }
            ObserveNativeStatus(args.Status, args.Error);
        }

        private void ObserveNativeStatus(GattServiceProviderAdvertisementStatus status, BluetoothError error)
        {
            var state = status switch
            {
                GattServiceProviderAdvertisementStatus.Created => CompanionAdvertisementState.Created,
                GattServiceProviderAdvertisementStatus.Started => CompanionAdvertisementState.Started,
                GattServiceProviderAdvertisementStatus.StartedWithoutAllAdvertisementData => CompanionAdvertisementState.Incomplete,
                GattServiceProviderAdvertisementStatus.Aborted => CompanionAdvertisementState.Aborted,
                GattServiceProviderAdvertisementStatus.Stopped => CompanionAdvertisementState.Stopped,
                _ => (CompanionAdvertisementState?)null,
            };
            if (state is not { } known) return;
            lock (_stateGate)
            {
                if (_lifecycle is not { } lifecycle) return;
                var fallback = known == CompanionAdvertisementState.Incomplete ? CompanionFailureReason.AdvertisementIncomplete :
                    _started.Task.IsCompletedSuccessfully ? CompanionFailureReason.AdvertisingStopped : CompanionFailureReason.AdvertisingFailed;
                CompanionFailureReason? failure = error == BluetoothError.Success ? null : MapError(error, fallback);
                Apply(lifecycle.Observe(known, failure));
            }
        }

        private void Apply(CompanionAdvertisementChange change)
        {
            switch (change.Kind)
            {
                case CompanionAdvertisementChangeKind.Started:
                    _started.TrySetResult();
                    break;
                case CompanionAdvertisementChangeKind.StartFailed:
                    _started.TrySetException(new CompanionBeaconException(change.Failure ?? CompanionFailureReason.AdvertisingFailed));
                    break;
                case CompanionAdvertisementChangeKind.Stopped:
                    _stopped.TrySetException(new CompanionBeaconException(change.Failure ?? CompanionFailureReason.AdvertisingStopped));
                    break;
            }
        }

        private async void ChallengeWritten(GattLocalCharacteristic _, GattWriteRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                var request = await args.GetRequestAsync();
                if (request is null) return;
                if (request.Offset == 0 && request.Value.Length == 20 && args.Session?.DeviceId.Id is { } client)
                {
                    using var reader = DataReader.FromBuffer(request.Value);
                    var value = new byte[20];
                    reader.ReadBytes(value);
                    if (proof.AcceptChallenge(client, value))
                    {
                        request.Respond();
                        return;
                    }
                }
                request.RespondWithProtocolError(0x03);
            }
            catch (Exception error) when (error is InvalidOperationException or COMException) { }
            finally { deferral.Complete(); }
        }

        private async void ResponseRead(GattLocalCharacteristic _, GattReadRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                var request = await args.GetRequestAsync();
                if (request is null) return;
                if (request.Offset == 0 && args.Session?.DeviceId.Id is { } client && proof.TakeResponse(client) is { } value)
                {
                    using var writer = new DataWriter();
                    writer.WriteBytes(value);
                    request.RespondWithValue(writer.DetachBuffer());
                }
                else request.RespondWithProtocolError(0x02);
            }
            catch (Exception error) when (error is InvalidOperationException or COMException) { }
            finally { deferral.Complete(); }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposing, 1) != 0)
            {
                await _disposed.Task.ConfigureAwait(false);
                return;
            }

            lock (_stateGate) _lifecycle?.End();
            try
            {
                TryCleanup(() => challenge.WriteRequested -= ChallengeWritten);
                TryCleanup(() => response.ReadRequested -= ResponseRead);
                provider.StopAdvertising();
                if (provider.AdvertisementStatus != GattServiceProviderAdvertisementStatus.Stopped)
                    await _nativeStopped.Task.WaitAsync(StopLimit).ConfigureAwait(false);
            }
            catch (TimeoutException) { }
            catch (Exception error) when (IsPlatformFailure(error)) { }
            finally
            {
                TryCleanup(() => provider.AdvertisementStatusChanged -= StatusChanged);
                _stopped.TrySetResult();
                _disposed.TrySetResult();
            }
        }

        private static void TryCleanup(Action action)
        {
            try { action(); }
            catch (Exception error) when (IsPlatformFailure(error)) { }
        }
    }
}

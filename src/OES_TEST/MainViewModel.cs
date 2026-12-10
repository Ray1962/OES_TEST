using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using Aqst.OesSpectrometer;
using Aqst.OesSpectrometer.Models;
using OxyPlot;

namespace OesTest;

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    public MainViewModel()
    {
        Device1 = new DeviceViewModel("OES #1", OxyColors.SteelBlue);
        Device2 = new DeviceViewModel("OES #2", OxyColors.OrangeRed);

        Device1.PropertyChanged += OnDevicePropertyChanged;
        Device2.PropertyChanged += OnDevicePropertyChanged;
        Device1.ConnectCoordinator = ConnectSlotFromPanelAsync;
        Device2.ConnectCoordinator = ConnectSlotFromPanelAsync;

        ConnectBothCommand    = new RelayCommand(async () => await ConnectBothAsync(),    () => !IsBusy && !(Device1.IsConnected && Device2.IsConnected));
        DisconnectBothCommand = new RelayCommand(async () => await DisconnectBothAsync(), () => !IsBusy && (Device1.IsConnected || Device2.IsConnected));
    }

    public DeviceViewModel Device1 { get; }
    public DeviceViewModel Device2 { get; }

    public RelayCommand ConnectBothCommand { get; }
    public RelayCommand DisconnectBothCommand { get; }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set { if (Set(ref _isBusy, value)) RaiseCanExec(); }
    }

    private string _statusMessage = "Ready";
    public string StatusMessage { get => _statusMessage; private set => Set(ref _statusMessage, value); }

    /// <summary>
    /// Connect every slot that is not connected yet. USB slots share one <see cref="OesDiscovery.OpenAllDevices"/>
    /// (see <see cref="PairUsbAsync"/>); test-mode and Ethernet slots take the standalone path.
    /// </summary>
    private async Task ConnectBothAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        StatusMessage = "Connecting both…";
        try
        {
            await PairUsbAsync(new[] { Device1, Device2 }.Where(s => !s.IsConnected).ToList());
            StatusMessage = $"Connect Both done. {DescribeSlot(Device1)}; {DescribeSlot(Device2)}.";
        }
        catch (Exception ex)
        {
            StatusMessage = "Connect Both error: " + ex.Message;
            MessageBox.Show(ex.ToString(), "Connect Both failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// A panel's own Connect. A USB slot goes through <see cref="PairUsbAsync"/> when the other panel holds a USB
    /// device (a plain connect would re-open it) or when this slot is looking for a replugged serial; anything
    /// else keeps the plain standalone connect.
    /// </summary>
    private async Task ConnectSlotFromPanelAsync(DeviceViewModel slot)
    {
        var other = ReferenceEquals(slot, Device1) ? Device2 : Device1;
        if (!SlotNeedsUsb(slot) || (slot.ReconnectSerial is null && !other.HoldsUsbDevice))
        {
            await slot.ConnectStandaloneAsync();
            return;
        }

        IsBusy = true;
        StatusMessage = $"{slot.Name}: pairing USB devices…";
        try
        {
            await PairUsbAsync(new[] { slot });
            StatusMessage = $"{DescribeSlot(Device1)}; {DescribeSlot(Device2)}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"{slot.Name} connect error: " + ex.Message;
            MessageBox.Show(ex.ToString(), $"{slot.Name} connect failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Connect <paramref name="targets"/>, opening USB devices once and handing each slot its own unit.
    /// <para>
    /// The native DLL lets a process open a device it already has open, and that stalls the handle in use;
    /// closing the second handle then hangs it for good (verified on the bench). So before enumerating, every
    /// other slot holding a USB device is disconnected, and it gets its own serial back afterwards — and its
    /// acquisition restarted — once all devices are open. Handles are matched to slots by serial — each discovery
    /// handle carries its own (<see cref="OpenedHandle.SerialNumber"/>, SDK 0.6.7) — so a unit that came back at another index after a replug still
    /// goes to its own panel. A target with no serial to look for takes the first unclaimed device.
    /// </para>
    /// </summary>
    private async Task PairUsbAsync(System.Collections.Generic.IReadOnlyList<DeviceViewModel> targets)
    {
        var paused = new[] { Device1, Device2 }
            .Where(s => !targets.Contains(s) && s.HoldsUsbDevice)
            .Select(s => (Slot: s, Serial: s.SerialNumber, WasAcquiring: s.IsAcquiring))
            .ToList();
        foreach (var p in paused) await p.Slot.DisconnectAsync();

        foreach (var t in targets.Where(t => !t.IsConnected && !SlotNeedsUsb(t)))
            await t.ConnectStandaloneAsync();

        var usbTargets = targets.Where(t => !t.IsConnected && SlotNeedsUsb(t)).ToList();
        if (usbTargets.Count == 0 && paused.Count == 0) return;

        var pool = (await Task.Run(() => OesDiscovery.OpenAllDevices()))
            .Select(h => (Handle: h, Serial: h.SerialNumber))
            .ToList();
        int found = pool.Count;
        Debug.WriteLine($"PairUsbAsync: {pool.Count} USB device(s): {string.Join(", ", pool.Select(p => p.Serial))}");

        async Task<bool> TakeAsync(DeviceViewModel slot, string? serial)
        {
            int i = serial is null ? (pool.Count > 0 ? 0 : -1) : pool.FindIndex(p => p.Serial == serial);
            if (i < 0) return false;
            var handle = pool[i].Handle;
            pool.RemoveAt(i);
            await slot.AttachAsync(handle); // the wrapper owns the handle from here, success or not
            return slot.IsConnected;
        }

        try
        {
            // Claimed serials first, so a target with nothing to look for cannot take someone else's unit.
            foreach (var p in paused)
                if (!await TakeAsync(p.Slot, p.Serial)) p.Slot.ReportNotFound(p.Serial);
            foreach (var t in usbTargets.Where(t => t.ReconnectSerial is not null))
            {
                string serial = t.ReconnectSerial!;
                t.ClearReconnectSerial(); // one attempt; the next Connect takes any free device
                if (!await TakeAsync(t, serial)) t.ReportNotFound(serial);
            }
            foreach (var t in usbTargets.Where(t => !t.IsConnected && t.ReconnectSerial is null && !t.IsBusy))
            {
                if (await TakeAsync(t, null)) continue;
                // No free USB device. A standalone connect would open index 0 — only safe if nobody holds one.
                if (!Device1.HoldsUsbDevice && !Device2.HoldsUsbDevice) await t.ConnectStandaloneAsync();
                else t.ReportNoFreeDevice(found);
            }
        }
        finally
        {
            foreach (var p in pool)
            {
                Debug.WriteLine($"PairUsbAsync: closing unused handle {p.Serial}");
                OesDiscovery.CloseHandle(p.Handle);
            }
        }

        foreach (var p in paused.Where(p => p.WasAcquiring && p.Slot.IsConnected))
            await p.Slot.StartAcquisitionAsync();
    }

    /// <summary>A slot needs a USB discovery handle only when it is neither test-mode nor Ethernet.</summary>
    private static bool SlotNeedsUsb(DeviceViewModel slot) =>
        !slot.ForceTestMode && slot.ConnectionType != OesConnectionType.Ethernet;

    /// <summary>Human-readable per-slot connection outcome, including the transport used.</summary>
    private static string DescribeSlot(DeviceViewModel slot)
    {
        string transport = slot.ConnectionType == OesConnectionType.Ethernet
            ? $"Ethernet {(string.IsNullOrWhiteSpace(slot.IpAddress) ? "" : slot.IpAddress)}".TrimEnd()
            : "USB";
        if (!slot.IsConnected) return $"{slot.Name}: not connected";
        if (slot.IsTestMode)   return $"{slot.Name}: {transport} → test mode";
        return $"{slot.Name}: {transport} connected ({slot.SerialNumber})";
    }

    private async Task DisconnectBothAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        StatusMessage = "Disconnecting…";
        try
        {
            await Task.WhenAll(Device1.DisconnectAsync(), Device2.DisconnectAsync());
            StatusMessage = "Disconnected.";
        }
        catch (Exception ex)
        {
            StatusMessage = "Disconnect Both error: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DeviceViewModel.IsConnected)
                           or nameof(DeviceViewModel.IsBusy)
                           or nameof(DeviceViewModel.ForceTestMode))
        {
            RaiseCanExec();
        }
    }

    private void RaiseCanExec()
    {
        ConnectBothCommand.RaiseCanExecuteChanged();
        DisconnectBothCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        Device1.PropertyChanged -= OnDevicePropertyChanged;
        Device2.PropertyChanged -= OnDevicePropertyChanged;
        Device1.Dispose();
        Device2.Dispose();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

using NightManager.Core.Contracts;
using NightManager.Core.Power;
using NINA.Core.Model;
using System.Linq;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// Power-cycling one port of the power box from the phone (<c>switch.cycle</c>): off, a wait, back to what it was,
    /// each step read back from NINA's switch hub. The rules and timing live in Core (Power.SwitchCycle).
    /// </summary>
    public sealed partial class NightManagerService {

        private string StartSwitchCycle(RemoteCommand command) {
            var (request, error) = SwitchCycle.Parse(command);
            if (request is null) {
                throw new InvalidOperationException(error);
            }
            var port = SwitchPort(request.Index);
            var exposing = SequenceRunningNow() || camera.GetInfo()?.IsExposing == true;
            if (SwitchCycle.Refusal(port, exposing, request.Anyway) is { } why) {
                throw new InvalidOperationException(why);
            }
            if (exposing) {
                NinaLog.Instance.Warning($"[NightManager] Power-cycling {port.Name} while exposing: confirmed twice on the phone.");
            }
            const string action = "switch.cycle";
            return Job(action, $"Power-cycling {port.Name}", t => SwitchCycle.Run(port, request.Off, new HubPort(this, (short)request.Index),
                (step, text) => JobStep(action, step, SwitchCycle.Steps, port.Name, text), token: t));
        }

        /// <summary>The port as the snapshot describes it, read fresh from NINA.</summary>
        private SwitchItem SwitchPort(int index) {
            var info = switchHub.GetInfo();
            if (info?.Connected != true) return null;
            var w = info.WritableSwitches?.FirstOrDefault(s => s.Id == index);
            if (w is not null) {
                return PowerPorts.Describe(w.Id, w.Name, StateCollector.Finite(w.Value), true, StateCollector.Finite(w.Minimum), StateCollector.Finite(w.Maximum), StateCollector.Finite(w.StepSize));
            }
            var r = info.ReadonlySwitches?.FirstOrDefault(s => s.Id == index);
            return r is null ? null : PowerPorts.Describe(r.Id, r.Name, StateCollector.Finite(r.Value), false);
        }

        /// <summary>One port of NINA's switch hub: set through NINA (as its own panel does), read back from its info.</summary>
        private sealed class HubPort(NightManagerService service, short index) : SwitchCycle.IPort {
            public Task Set(double value, CancellationToken token) =>
                service.switchHub.SetSwitchValue(index, value, new Progress<ApplicationStatus>(), token);

            public double? Read() {
                var w = service.switchHub.GetInfo()?.WritableSwitches?.FirstOrDefault(s => s.Id == index);
                return w is null ? null : StateCollector.Finite(w.Value);
            }
        }
    }
}

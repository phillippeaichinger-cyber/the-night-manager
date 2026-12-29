using NINA.Astrometry.Interfaces;
using NINA.Core.Utility.WindowService;
using NINA.Equipment.Interfaces;
using NINA.PlateSolving.Interfaces;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem.Autofocus;
using NINA.Sequencer.SequenceItem.Imaging;
using NINA.Sequencer.SequenceItem.Platesolving;
using NINA.Sequencer.Trigger.Autofocus;
using NINA.WPF.Base.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using NINA.WPF.Base.Interfaces.ViewModel;
using System.ComponentModel.Composition;

namespace NightManager.Plugin.Runtime {

    /// <summary>
    /// NINA's own instructions made with their public constructors (the ones NINA itself uses), so plans from the app
    /// and hands-on autofocus or centring work before any sequence has run. The services they need are asked of NINA
    /// as "import many" lists, which are satisfied whether NINA offers none, one or several: a missing service leaves
    /// that instruction to the sequencer factory instead and can never stop the plugin from loading.
    /// </summary>
    public sealed partial class NightManagerService {
        [ImportMany] public IEnumerable<Lazy<IFramingAssistantVM>> NinaFramingAssistantOffers { get; set; }
        private IFramingAssistantVM NinaFramingAssistant => One(NinaFramingAssistantOffers);
        [ImportMany] public IEnumerable<Lazy<IApplicationMediator>> NinaApplicationOffers { get; set; }
        private IApplicationMediator NinaApplication => One(NinaApplicationOffers);
        [ImportMany] public IEnumerable<Lazy<IPlanetariumFactory>> NinaPlanetariumFactoryOffers { get; set; }
        private IPlanetariumFactory NinaPlanetariumFactory => One(NinaPlanetariumFactoryOffers);
        [ImportMany] public IEnumerable<Lazy<IImageHistoryVM>> NinaImageHistoryOffers { get; set; }
        private IImageHistoryVM NinaImageHistory => One(NinaImageHistoryOffers);
        [ImportMany] public IEnumerable<Lazy<IDomeFollower>> NinaDomeFollowerOffers { get; set; }
        private IDomeFollower NinaDomeFollower => One(NinaDomeFollowerOffers);
        [ImportMany] public IEnumerable<Lazy<IPlateSolverFactory>> NinaPlateSolverFactoryOffers { get; set; }
        private IPlateSolverFactory NinaPlateSolverFactory => One(NinaPlateSolverFactoryOffers);
        [ImportMany] public IEnumerable<Lazy<IWindowServiceFactory>> NinaWindowServiceFactoryOffers { get; set; }
        private IWindowServiceFactory NinaWindowServiceFactory => One(NinaWindowServiceFactoryOffers);
        [ImportMany] public IEnumerable<Lazy<IAutoFocusVMFactory>> NinaAutoFocusVMFactoryOffers { get; set; }
        private IAutoFocusVMFactory NinaAutoFocusVMFactory => One(NinaAutoFocusVMFactoryOffers);
#if NINA33
        [ImportMany] public IEnumerable<Lazy<NINA.Sequencer.Logic.ISymbolBroker>> NinaSymbolBrokerOffers { get; set; }
        private NINA.Sequencer.Logic.ISymbolBroker NinaSymbolBroker => One(NinaSymbolBrokerOffers);
#endif

        private static T One<T>(IEnumerable<Lazy<T>> offers) where T : class {
            try {
                return offers?.FirstOrDefault()?.Value;
            } catch (Exception) {
                return null;
            }
        }

        private static bool All(params object[] services) => services.All(s => s is not null);

        /// <summary>
        /// A new instruction, trigger or target container of the given NINA type, or null when it can't be made this
        /// way (a service NINA didn't offer, a constructor that changed): the caller then tries the factory.
        /// </summary>
        internal object BuildNinaItem(Type type) => Labelled(BuildBare(type));

        /// <summary>
        /// NINA's factory gives each instruction its name, description, category and icon from the type's export
        /// metadata; a constructor does not. The same public metadata is applied here, so a directly made
        /// instruction never shows as a blank row. Only what is still empty is filled in.
        /// </summary>
        private static object Labelled(object made) {
            if (made is not NINA.Sequencer.ISequenceEntity entity) {
                return made;
            }
            try {
                foreach (var data in made.GetType().GetCustomAttributes(typeof(ExportMetadataAttribute), false).Cast<ExportMetadataAttribute>()) {
                    if (data.Value is not string value || value.Length == 0) {
                        continue;
                    }
                    switch (data.Name) {
                        case "Name" when string.IsNullOrEmpty(entity.Name):
                            entity.Name = Label(value);
                            break;
                        case "Description" when string.IsNullOrEmpty(entity.Description):
                            entity.Description = Label(value);
                            break;
                        case "Category" when string.IsNullOrEmpty(entity.Category):
                            entity.Category = Label(value);
                            break;
                        case "Icon" when entity.Icon is null:
                            if (System.Windows.Application.Current?.TryFindResource(value) is System.Windows.Media.GeometryGroup icon) {
                                entity.Icon = icon;
                            }
                            break;
                    }
                }
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"{made.GetType().Name} was made without its name and icon: {ex.Message}");
            }
            return made;
        }

        /// <summary>NINA's label keys ("Lbl_…") in the language NINA is set to; anything else as written.</summary>
        private static string Label(string value) {
            if (!value.StartsWith("Lbl_", StringComparison.Ordinal)) {
                return value;
            }
            var text = NINA.Core.Locale.Loc.Instance[value];
            return string.IsNullOrEmpty(text) ? value : text;
        }

        private object BuildBare(Type type) {
            try {
                if (type == typeof(DeepSkyObjectContainer)) {
#if NINA33
                    return All(NinaFramingAssistant, NinaApplication, NinaPlanetariumFactory, NinaSymbolBroker)
                        ? new DeepSkyObjectContainer(profiles, nighttime, NinaFramingAssistant, NinaApplication, NinaPlanetariumFactory, camera, filterWheel, NinaSymbolBroker) : null;
#else
                    return All(NinaFramingAssistant, NinaApplication, NinaPlanetariumFactory)
                        ? new DeepSkyObjectContainer(profiles, nighttime, NinaFramingAssistant, NinaApplication, NinaPlanetariumFactory, camera, filterWheel) : null;
#endif
                }
                if (type == typeof(Center)) {
                    return All(NinaDomeFollower, NinaPlateSolverFactory, NinaWindowServiceFactory)
                        ? new Center(profiles, telescope, imaging, filterWheel, guider, dome, NinaDomeFollower, NinaPlateSolverFactory, NinaWindowServiceFactory) : null;
                }
                if (type == typeof(CenterAndRotate)) {
                    return All(NinaDomeFollower, NinaPlateSolverFactory, NinaWindowServiceFactory)
                        ? new CenterAndRotate(profiles, telescope, imaging, rotator, filterWheel, guider, dome, NinaDomeFollower, NinaPlateSolverFactory, NinaWindowServiceFactory) : null;
                }
                if (type == typeof(SmartExposure)) {
#if NINA33
                    return All(NinaImageHistory) ? new SmartExposure(profiles, camera, imaging, imageSave, NinaImageHistory, filterWheel, guider, safety) : null;
#else
                    return All(NinaImageHistory) ? new SmartExposure(profiles, camera, imaging, imageSave, NinaImageHistory, filterWheel, guider) : null;
#endif
                }
                if (type == typeof(RunAutofocus)) {
                    return All(NinaImageHistory, NinaAutoFocusVMFactory) ? new RunAutofocus(profiles, NinaImageHistory, camera, filterWheel, focuser, NinaAutoFocusVMFactory) : null;
                }
                if (!All(NinaImageHistory, NinaAutoFocusVMFactory)) {
                    return null;
                }
#if NINA33
                if (type == typeof(AutofocusAfterFilterChange)) return new AutofocusAfterFilterChange(profiles, NinaImageHistory, camera, filterWheel, focuser, NinaAutoFocusVMFactory, safety);
                if (type == typeof(AutofocusAfterTimeTrigger)) return new AutofocusAfterTimeTrigger(profiles, NinaImageHistory, camera, filterWheel, focuser, NinaAutoFocusVMFactory, safety);
                if (type == typeof(AutofocusAfterTemperatureChangeTrigger)) return new AutofocusAfterTemperatureChangeTrigger(profiles, NinaImageHistory, camera, filterWheel, focuser, NinaAutoFocusVMFactory, safety);
#else
                if (type == typeof(AutofocusAfterFilterChange)) return new AutofocusAfterFilterChange(profiles, NinaImageHistory, camera, filterWheel, focuser, NinaAutoFocusVMFactory);
                if (type == typeof(AutofocusAfterTimeTrigger)) return new AutofocusAfterTimeTrigger(profiles, NinaImageHistory, camera, filterWheel, focuser, NinaAutoFocusVMFactory);
                if (type == typeof(AutofocusAfterTemperatureChangeTrigger)) return new AutofocusAfterTemperatureChangeTrigger(profiles, NinaImageHistory, camera, filterWheel, focuser, NinaAutoFocusVMFactory);
#endif
                return null;
            } catch (Exception ex) {
                NinaLog.Instance.Debug($"{type.Name} could not be made directly ({ex.Message}); the sequencer factory is tried instead.");
                return null;
            }
        }
    }
}

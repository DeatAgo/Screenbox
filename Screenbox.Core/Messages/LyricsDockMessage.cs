using Screenbox.Core.Enums;
using Screenbox.Core.ViewModels;

namespace Screenbox.Core.Messages;

public sealed record LyricsDockMessage(PropertiesDockMode Mode, MediaViewModel? Media = null, bool IsOpen = true);

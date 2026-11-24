using System.ComponentModel;

namespace ProcessYard.Windows.Processes;

internal sealed class ProcessCreationException(int error) : Win32Exception(error);
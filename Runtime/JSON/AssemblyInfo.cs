using System.Runtime.CompilerServices;

// The startup bootstrap installs JsonUtilitySerializer through JsonSerializer.InstallStartupDefault (#1042).
[assembly: InternalsVisibleTo("TurboHTTP.Complete")]

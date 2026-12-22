using System.Runtime.CompilerServices;

// Isolated fixtures can seed boundary states without a gameplay grant/import API.
[assembly: InternalsVisibleTo("Aetherforge.Checks")]
[assembly: InternalsVisibleTo("Aetherforge.NavigationChecks")]

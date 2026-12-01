using Microsoft.AspNetCore.SignalR;

// Doble de prueba del hub de Blazor para FiltroCircuitosBlazorTests. El real (Microsoft.AspNetCore.Components.Server.ComponentHub)
// es interno del framework y el filtro lo reconoce por su nombre completo, así que el doble vive en el mismo espacio de
// nombres y con el mismo nombre. Solo aporta los métodos que el filtro distingue; los tests simulan su comportamiento.
namespace Microsoft.AspNetCore.Components.Server
{
    internal sealed class ComponentHub : Hub
    {
        public ValueTask<string?> StartCircuit(string baseUri, string uri, string serializedComponentRecords, string applicationState) =>
            ValueTask.FromResult<string?>(null);

        public ValueTask<string?> ResumeCircuit(string circuitIdSecret, string baseUri, string uri, string rootComponents, string applicationState) =>
            ValueTask.FromResult<string?>(null);

        public ValueTask<bool> ConnectCircuit(string circuitIdSecret) => ValueTask.FromResult(false);
    }
}

using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Inbound.ContratosAcceso;

// Infracciones de prueba de InstantaneaSoloPorLecturaConVisibilidadTests: abren la instantánea desde un async, desde una
// lambda y desde un ayudante de otra carpeta. Viven en el ensamblado de tests, no en el de Application, así que la medida de
// verdad no las recorre.

namespace CaeManager.Application.Visitas.InstantaneaSintetica
{
    public sealed class AbreLaEstricta(IComunicacionesQueryContext comunicaciones)
    {
        public async Task<int> Handle(CancellationToken cancellationToken)
        {
            await Task.Yield();
            return await comunicaciones.EnInstantaneaDeLecturaEstrictaAsync(_ => Task.FromResult(0), cancellationToken);
        }
    }
}

namespace CaeManager.Application.Comunicaciones.InstantaneaSintetica
{
    public sealed class AbreLaDeOtroPuerto(IContratosAccesoQueryContext contratos)
    {
        public Func<Task<int>> Handle(CancellationToken cancellationToken) =>
            () => contratos.EnInstantaneaDeLecturaAsync(_ => Task.FromResult(0), cancellationToken);
    }
}

namespace CaeManager.Application.OtraCarpeta.InstantaneaSintetica
{
    public static class AyudanteQueLaAbre
    {
        public static Task<int> LeerAsync(IComunicacionesQueryContext comunicaciones) =>
            comunicaciones.EnInstantaneaDeLecturaAsync(_ => Task.FromResult(0));
    }
}

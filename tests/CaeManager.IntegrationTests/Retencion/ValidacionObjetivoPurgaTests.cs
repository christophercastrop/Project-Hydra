using System.Text.Json;
using CaeManager.Infrastructure.Persistence.Repositories;
using Xunit;

namespace CaeManager.IntegrationTests.Retencion;

public class ValidacionObjetivoPurgaTests
{
    [Fact]
    public void Rechaza_un_evento_de_otra_solicitud_o_con_identificadores_o_recuentos_incoherentes()
    {
        var id = Guid.NewGuid();
        var valido = new ObjetivoPurgaRegistrado(id, Guid.NewGuid(), 2, Guid.NewGuid(), 2);
        void Rechazar(ObjetivoPurgaRegistrado fila) =>
            Assert.Throws<InvalidOperationException>(() => ObjetivoPurgaRegistrado.Leer(id, 1, JsonSerializer.Serialize(fila)));

        Assert.Equal(valido, ObjetivoPurgaRegistrado.Leer(id, 1, JsonSerializer.Serialize(valido)));
        Rechazar(valido with { SolicitudId = Guid.NewGuid() });
        Rechazar(valido with { ObjetivoId = Guid.Empty });
        Rechazar(valido with { ApunteId = Guid.Empty });
        Rechazar(valido with { Cantidad = 0 });
        Rechazar(valido with { Candidatos = 1 });
    }

    [Fact]
    public void Rechaza_una_version_desconocida_o_un_evento_nulo()
    {
        var id = Guid.NewGuid();
        var fila = new ObjetivoPurgaRegistrado(id, Guid.NewGuid(), 1, null, 1);
        Assert.Throws<InvalidOperationException>(() => ObjetivoPurgaRegistrado.Leer(id, 2, JsonSerializer.Serialize(fila)));
        Assert.Throws<InvalidOperationException>(() => ObjetivoPurgaRegistrado.Leer(id, 1, "null"));
    }
}

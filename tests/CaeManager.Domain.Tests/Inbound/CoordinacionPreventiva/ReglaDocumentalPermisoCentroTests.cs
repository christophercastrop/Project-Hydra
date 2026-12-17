using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.CoordinacionPreventiva;

public class ReglaDocumentalPermisoCentroTests
{
    [Fact]
    public void La_revision_conserva_la_seleccion_y_solo_se_retira_con_una_revision_posterior()
    {
        var centro = Guid.NewGuid();
        var actividad = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var ahora = new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
        Guid[] cursos = [Guid.NewGuid(), Guid.NewGuid()];
        var copia = cursos.ToArray();
        var entrega = Guid.NewGuid();
        var primera = ReglaDocumentalPermisoCentro.Configurar(centro, actividad, TipoPermisoTrabajo.Electrico,
            null, cursos, [entrega], actor, ahora);
        cursos[0] = Guid.Empty;
        primera.Formacion[0] = Guid.Empty;
        primera.Formacion.Should().Equal(copia.Order());
        var repetida = () => ReglaDocumentalPermisoCentro.Configurar(centro, actividad, primera.Tipo,
            primera, copia.Reverse().ToArray(), [entrega], actor, ahora);
        repetida.Should().Throw<InvalidOperationException>();
        var cruzada = () => ReglaDocumentalPermisoCentro.Configurar(centro, actividad, TipoPermisoTrabajo.EnAltura,
            primera, [], [], actor, ahora);
        cruzada.Should().Throw<ArgumentException>();
        var ambigua = () => ReglaDocumentalPermisoCentro.Configurar(centro, actividad, primera.Tipo,
            primera, copia, [copia[0]], actor, ahora);
        ambigua.Should().Throw<ArgumentException>();
        var retirada = ReglaDocumentalPermisoCentro.Configurar(centro, actividad, primera.Tipo, primera, [], [], actor, ahora);
        retirada.Revision.Should().Be(2);
        retirada.AnteriorId.Should().Be(primera.Id);
        retirada.Formacion.Should().BeEmpty();
        retirada.EntregaEpi.Should().BeEmpty();
        primera.EntregaEpi.Should().Equal(entrega);
    }
}

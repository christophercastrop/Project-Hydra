using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.CoordinacionPreventiva;

public class MatrizConcurrenciaCentroTests
{
    [Fact]
    public void La_revision_conserva_los_pares_anteriores_y_distingue_las_actividades_que_deben_seguir_activas()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var centro = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var ahora = DateTime.UtcNow;
        var primera = MatrizConcurrenciaCentro.Configurar(centro, null, [new(b, a), new(a, b)], actor, ahora);
        primera.ActividadesPorPares[0] = Guid.Empty;
        primera.Pares().Should().ContainSingle();
        MatrizConcurrenciaCentro.ActividadesDeParesNuevos(primera, [new(a, b), new(b, a), new(b, c)])
            .Should().BeEquivalentTo(new[] { b, c });
        FluentActions.Invoking(() => MatrizConcurrenciaCentro.Configurar(centro, primera, [new(a, b)], actor, ahora))
            .Should().Throw<InvalidOperationException>();
        var segunda = MatrizConcurrenciaCentro.Configurar(centro, primera, [], actor, ahora);
        segunda.Revision.Should().Be(2);
        segunda.AnteriorId.Should().Be(primera.Id);
        segunda.Pares().Should().BeEmpty();
        primera.Pares().Should().ContainSingle();
    }

    [Fact]
    public void No_se_encadena_una_revision_de_otro_Centro_ni_se_admiten_actividades_sin_identificar()
    {
        var centro = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var ahora = DateTime.UtcNow;
        ParActividades[] reglas = [new(Guid.NewGuid(), Guid.NewGuid())];
        var matriz = MatrizConcurrenciaCentro.Configurar(centro, null, reglas, actor, ahora);
        FluentActions.Invoking(() => MatrizConcurrenciaCentro.Configurar(Guid.NewGuid(), matriz, [], actor, ahora))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => MatrizConcurrenciaCentro.Configurar(centro, matriz, [new(Guid.Empty, Guid.NewGuid())], actor, ahora))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => MatrizConcurrenciaCentro.Configurar(centro, matriz, [], actor, ahora.AddDays(-1)))
            .Should().Throw<ArgumentException>();
    }
}

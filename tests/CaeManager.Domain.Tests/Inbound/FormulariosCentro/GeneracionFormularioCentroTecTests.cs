using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Inbound.FormulariosCentro;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.FormulariosCentro;

public class GeneracionFormularioCentroTecTests
{
    private readonly Guid _tec = Guid.NewGuid();

    private GeneracionFormularioCentroTec Crear(Guid[] asignaciones, Guid? destinatario = null, string? clave = null) =>
        new(_tec, destinatario ?? Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, "es-ES", clave ?? $"{_tec:N}/copia.pdf",
            new string('A', 64), Guid.NewGuid(), DateTime.UtcNow, false, asignaciones);

    [Fact]
    public void La_copia_conserva_su_seleccion_y_oculta_datos_de_archivo_y_asignaciones_en_auditoria()
    {
        var id = Guid.NewGuid();
        var ids = new[] { id };
        var copia = Crear(ids);
        ids[0] = Guid.NewGuid();
        copia.Asignaciones[0] = Guid.NewGuid();
        copia.Asignaciones.Should().Equal(id);
        copia.Idioma.Should().Be("es-es");
        copia.HuellaSha256.Should().Be(new string('a', 64));
        ((IPropiedadesSensiblesAuditoria)copia).PropiedadesSensiblesAuditoria.Should().Contain(
            [nameof(copia.Asignaciones), nameof(copia.ArchivoUrl), nameof(copia.HuellaSha256)]);
    }

    [Fact]
    public void Rechaza_la_seleccion_ambigua_y_las_claves_fuera_del_tenant_propietario()
    {
        var id = Guid.NewGuid();
        FluentActions.Invoking(() => Crear([id, id])).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Crear([Guid.Empty])).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Crear(Enumerable.Range(0, 201).Select(_ => Guid.NewGuid()).ToArray()))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Crear([], _tec)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Crear([], clave: $"{Guid.NewGuid():N}/copia.pdf")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Crear([], clave: $"{_tec:N}/../copia.pdf")).Should().Throw<ArgumentException>();
    }
}

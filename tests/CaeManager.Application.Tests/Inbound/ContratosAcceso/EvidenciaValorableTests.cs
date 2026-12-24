using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// La proyección con la que se cargan las evidencias de varios contratos copia cada dato de la entidad sin cruzarlo con otro
/// del mismo tipo.
/// </summary>
public class EvidenciaValorableTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void La_proyeccion_copia_cada_dato_de_la_evidencia(bool deAptitud)
    {
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(),
            new EvidenciaInbound.Sujeto(Guid.NewGuid(), "Pilar Sanjuán", "12345678Z"),
            new DateOnly(2026, 6, 1), new DateOnly(2027, 6, 1), deAptitud, deAptitud ? ConclusionAptitud.NoApto : null,
            new EvidenciaInbound.ArchivoCopiado("copias/original.pdf", new string('a', 64)), Guid.NewGuid(),
            new DateTime(2026, 6, 3, 8, 0, 0, DateTimeKind.Utc), new DateTime(2026, 6, 2, 8, 0, 0, DateTimeKind.Utc),
            evidenciaAnteriorId: Guid.NewGuid());
        Fijar(nameof(EntidadBase.TenantId));
        Fijar(nameof(EntidadBase.Version));
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", Guid.NewGuid(),
            new DateTime(2026, 6, 4, 8, 0, 0, DateTimeKind.Utc));

        var copia = EvidenciaValorable.DeEvidencia.Compile()(evidencia);

        var datos = typeof(IEvidenciaValorable).GetProperties();
        datos.Should().HaveCount(18);
        foreach (var dato in datos)
            dato.GetValue(copia).Should().Be(dato.GetValue(evidencia), dato.Name);
        datos.Select(d => d.GetValue(evidencia)).OfType<Guid>().Should().HaveCount(deAptitud ? 8 : 9)
            .And.OnlyHaveUniqueItems("con dos identificadores iguales la prueba no vería que se cruzan")
            .And.NotContain(Guid.Empty);

        // El accesor privado solo se ve desde la clase que declara la propiedad.
        void Fijar(string nombre) => typeof(EntidadBase).GetProperty(nombre)!.DeclaringType!.GetProperty(nombre)!
            .SetValue(evidencia, Guid.NewGuid());
    }
}

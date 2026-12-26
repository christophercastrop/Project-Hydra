using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionAceptada;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionRechazada;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionSubida;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>Anotar exige la versión que se vio: una pantalla anterior a un cambio de la acreditación no la pisa.</summary>
public class VersionVistaDeLaAcreditacionTests
{
    [Theory]
    [InlineData("subida")]
    [InlineData("aceptada")]
    [InlineData("rechazada")]
    public async Task Con_la_version_de_antes_del_cambio_de_plataforma_no_se_anota(string operacion)
    {
        var documento = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, Guid.NewGuid());
        acreditacion.MarcarSubida();
        var vista = acreditacion.Version;
        acreditacion.ReiniciarPorCambioDePlataforma();
        var documentos = new DocumentoRepositorioFalso();
        documentos.Agregar(documento);
        var acreditaciones = new AcreditacionDocumentoPlataformaRepositorioFalso();
        acreditaciones.Agregar(acreditacion);
        var alcance = new AlcanceDatosServiceFalso();
        var proyectos = new ProyectosQueryContextFalso();
        var centros = new CentrosQueryContextFalso();
        var unit = new UnitOfWorkFalso();

        Result resultado = operacion switch
        {
            "subida" => await new MarcarAcreditacionSubidaCommandHandler(acreditaciones, documentos, alcance, proyectos, centros, unit)
                .Handle(new(acreditacion.Id, vista), CancellationToken.None),
            "aceptada" => await new MarcarAcreditacionAceptadaCommandHandler(acreditaciones, documentos, alcance, proyectos, centros, unit)
                .Handle(new(acreditacion.Id, VigenciaEnPlataforma.NoVenceAqui, vista), CancellationToken.None),
            _ => await new MarcarAcreditacionRechazadaCommandHandler(acreditaciones, documentos, alcance, proyectos, centros, unit)
                .Handle(new(acreditacion.Id, CausaRechazoAcreditacion.Ilegible, "Firma ilegible", vista), CancellationToken.None),
        };

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        acreditacion.Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
        unit.VecesGuardado.Should().Be(0);
    }
}

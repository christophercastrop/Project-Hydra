using CaeManager.Application.Common;
using CaeManager.Application.Documentos.ValidacionOficial;
using CaeManager.Application.Documentos.ValidacionOficial.Parsers;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.DocumentosIa;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos.ValidacionOficial;

/// <summary>
/// Un PDF que pasa los límites de la lectura no se ha comprobado: el análisis termina, pero nunca con un resultado bueno, y
/// deja una revisión que no se puede aceptar porque no lleva fecha.
/// </summary>
public class LecturaCortadaEnLaValidacionOficialTests
{
    private static readonly DateOnly Hoy = new(2026, 8, 4);

    [Theory]
    [InlineData("firmas", false)]
    [InlineData("firmas", true)]
    [InlineData("texto", false)]
    [InlineData("texto", true)]
    public async Task Lo_que_no_se_pudo_leer_queda_pendiente_de_una_persona_y_sin_fecha_que_aceptar(string cortada, bool conRevisionPrevia)
    {
        var mundo = new MundoAcreditaciones();
        var tipo = mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa);
        tipo.EstablecerPerfilDocumentoOficial(PerfilDocumentoOficial.CorrienteTgss);
        var almacen = new FileStorageServiceFalso();
        var documento = Documento.DeEmpresa(mundo.EmpresaId, tipo.Id, Hoy, VigenciaDocumento.NoCaduca,
            await almacen.GuardarAsync(new MemoryStream([1, 2, 3]), "corriente.pdf"));
        mundo.DocumentosContexto.ListaDocumentos.Add(documento);
        var revisiones = mundo.DocumentosContexto.ListaRevisionesIaDocumento;
        if (conRevisionPrevia)
            revisiones.Add(RevisionIaDocumento.Crear(documento.Id, 96, "Certificado", Hoy, Hoy.AddMonths(6), true, "Pendiente de confirmar."));
        var verificaciones = new VerificacionesEnMemoria();
        var servicio = new ValidacionDocumentoOficialService(
            mundo.DocumentosContexto, mundo.TiposDocumentoContexto, new EmpresasQueryContextFalso(), almacen,
            new Verificador(cortada == "firmas"
                ? Result.Fallo<ResultadoVerificacionFirmasPdf>(ErroresLecturaPdf.DelLimite())
                : Result.Exito(FirmaValida())),
            new ExtractorTextoDigitalServiceFalso(Result.Fallo<IReadOnlyList<string>>(ErroresLecturaPdf.DelLimite())),
            new ParserDocumentoOficialRegistry([new ParserCorrienteTgss()]),
            new FirmaDigitalDocumentoRepositorioFalso(), verificaciones, new RevisionesEnMemoria(revisiones),
            new UnitOfWorkFalso(), NullLogger<ValidacionDocumentoOficialService>.Instance);

        await servicio.ProcesarDocumentoAsync(documento.Id);

        var verificacion = verificaciones.Guardadas.Should().ContainSingle().Subject;
        verificacion.Decision.Should().Be(
            cortada == "firmas" ? DecisionValidacionOficial.SinFirmaValida : DecisionValidacionOficial.RevisionRequerida);
        verificacion.ResultadoCotejo.Should().NotBe(ResultadoCotejoDocumentoOficial.Coincide);
        verificacion.FechaEmisionDetectada.Should().BeNull();
        verificacion.CifDetectado.Should().BeNull();
        var revision = revisiones.Should().ContainSingle().Subject;
        revision.Resuelta.Should().BeFalse();
        revision.FechaEmisionDetectada.Should().BeNull("sin fecha, el servidor no deja aceptar la lectura");
        revision.FechaVencimientoDetectada.Should().BeNull();
    }

    /// <summary>Sin memoria libre no se ha leído nada: sale con su tipo, que quien procesa la cola aplaza sin gastar un intento.</summary>
    [Fact]
    public async Task Sin_memoria_para_abrir_el_archivo_no_hay_resultado_y_la_falta_de_memoria_sale_sin_envolver()
    {
        var mundo = new MundoAcreditaciones();
        var tipo = mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa);
        tipo.EstablecerPerfilDocumentoOficial(PerfilDocumentoOficial.CorrienteTgss);
        var documento = Documento.DeEmpresa(mundo.EmpresaId, tipo.Id, Hoy, VigenciaDocumento.NoCaduca, "corriente.pdf");
        mundo.DocumentosContexto.ListaDocumentos.Add(documento);
        var verificaciones = new VerificacionesEnMemoria();
        var servicio = new ValidacionDocumentoOficialService(
            mundo.DocumentosContexto, mundo.TiposDocumentoContexto, new EmpresasQueryContextFalso(), new AlmacenSinMemoria(),
            new Verificador(Result.Exito(FirmaValida())),
            new ExtractorTextoDigitalServiceFalso(Result.Exito<IReadOnlyList<string>>([])),
            new ParserDocumentoOficialRegistry([new ParserCorrienteTgss()]),
            new FirmaDigitalDocumentoRepositorioFalso(), verificaciones, new RevisionesEnMemoria(mundo.DocumentosContexto.ListaRevisionesIaDocumento),
            new UnitOfWorkFalso(), NullLogger<ValidacionDocumentoOficialService>.Instance);

        await servicio.Invoking(s => s.ProcesarDocumentoAsync(documento.Id)).Should().ThrowExactlyAsync<PresupuestoMemoriaAgotadoException>();

        verificaciones.Guardadas.Should().BeEmpty();
    }

    private static ResultadoVerificacionFirmasPdf FirmaValida() => new(NivelConfianzaDocumental.FirmaValida,
    [
        new FirmaPdfVerificada(0, EstadoFirmaPdf.Valida, CadenaConfiable: true, ComprobacionRevocacion.ComprobadaEnLinea,
            "AC de prueba", "01", EsSelloDeOrgano: true, "ORGANISMO DE PRUEBA", "Q0000000A", new DateTime(2026, 8, 4, 10, 0, 0, DateTimeKind.Utc),
            TieneSelloDeTiempo: true, CubreDocumentoCompleto: true, MotivoInvalidez: null),
    ]);

    private sealed class Verificador(Result<ResultadoVerificacionFirmasPdf> resultado) : IVerificadorFirmaPdfService
    {
        public Task<Result<ResultadoVerificacionFirmasPdf>> VerificarAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default) =>
            Task.FromResult(resultado);
    }

    private sealed class VerificacionesEnMemoria : IVerificacionDocumentoOficialRepository
    {
        public List<VerificacionDocumentoOficial> Guardadas { get; } = [];

        public void Agregar(VerificacionDocumentoOficial verificacion) => Guardadas.Add(verificacion);

        public Task<VerificacionDocumentoOficial?> ObtenerPorDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Guardadas.SingleOrDefault(v => v.DocumentoId == documentoId));

        public void Eliminar(VerificacionDocumentoOficial verificacion) => Guardadas.Remove(verificacion);
    }

    private sealed class RevisionesEnMemoria(List<RevisionIaDocumento> revisiones) : IRevisionIaDocumentoRepository
    {
        public Task<RevisionIaDocumento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(revisiones.SingleOrDefault(r => r.Id == id));

        public void Agregar(RevisionIaDocumento revision) => revisiones.Add(revision);
    }
}

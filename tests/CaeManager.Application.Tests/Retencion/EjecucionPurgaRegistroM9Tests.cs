using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Retencion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Retencion;
using FluentAssertions;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Tests.Retencion;

public sealed class EjecucionPurgaRegistroM9Tests
{
    [Fact]
    public async Task Si_falla_el_borrado_queda_la_clave_apuntada_y_la_incidencia_y_el_registro_omite_la_clave_del_archivo()
    {
        const string archivo = "tenant/documento-ficticio.pdf";
        var tenantPropietarioId = Guid.NewGuid();
        var hoy = new DateOnly(2031, 6, 10);
        var tipo = new TipoDocumento("Certificado", 12, false, 1, AmbitoAplicacion.Cliente);
        var documento = Documento.DeCliente(Guid.NewGuid(), tipo.Id, hoy.AddYears(-7),
            VigenciaDocumento.VenceEl(hoy.AddYears(-6)), archivoUrl: archivo);
        var (solicitud, propuestos) = SolicitudPurga.DeDocumentos([documento.Id], hoy.AddYears(-5));
        solicitud.Programar(hoy, Guid.NewGuid(), hoy);
        foreach (var entidad in new EntidadConTenant[] { documento, tipo, solicitud, propuestos.Single() })
            typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(entidad, tenantPropietarioId);

        var retencion = new RetencionEnMemoria(solicitud, propuestos);
        var documentos = new DocumentosQueryContextFalso { ListaDocumentos = { documento } };
        var tipos = new TiposDocumentoQueryContextFalso { ListaTiposDocumento = { tipo } };
        var registro = new RegistroQueCapturaTodo<EjecucionPurgaService>();
        var apuntes = new RegistroArchivosPendientesFalso();
        var servicio = new EjecucionPurgaService(
            asignacionesContext: new AsignacionesQueryContextFalso(), documentosContext: documentos,
            trabajadoresContext: new Plantillas.TrabajadoresQueryContextFalso(), visitasContext: null!,
            retencionContext: retencion, configuracionContext: new ConfiguracionQueryContextFalso(), tiposDocumentoContext: tipos,
            solicitudRepositorio: retencion, extraccionIaCacheRepositorio: new DocumentosIa.ExtraccionIaCacheRepositorioFalso(),
            almacenamiento: new AlmacenQueNoBorra(), registroArchivos: apuntes,
            tenantActual: new TenantActualFijo(tenantPropietarioId), unitOfWork: new UnitOfWorkFalso(),
            transaccion: new TransaccionDeComandoFalsa(), enmascaradoAuditoria: null!,
            alertaOperativa: new AlertaOperativaInerte(),
            opciones: Options.Create(new RetencionDatosOptions { Activa = true }), logger: registro);

        (await servicio.EjecutarAsync(solicitud.Id, hoy)).Should().Be(0);

        documento.EstaAnonimizado.Should().BeTrue();
        apuntes.Claves.Should().Equal([(tenantPropietarioId, archivo)], "sin la clave, nadie encontraría el archivo que queda");
        solicitud.ResultadoEjecucion.Should().Be(ResultadoEjecucionPurga.ConIncidencias);
        solicitud.SuprimidosEnEjecucion.Should().Be(0);
        retencion.Incidencias.Should().ContainSingle()
            .Which.ObjetivoId.Should().Be(documento.Id);
        registro.DebeRegistrarDiagnostico("No se pudo borrar el archivo del documento",
            nameof(IOException), $"DocumentoId={documento.Id}");
        registro.DebeEstarLimpioDeDatosPersonales(archivo);
    }

    private sealed class RetencionEnMemoria(SolicitudPurga solicitud, IReadOnlyList<DocumentoPropuestoPurga> propuestos)
        : IRetencionQueryContext, ISolicitudPurgaRepository
    {
        public List<IncidenciaPurga> Incidencias { get; } = [];
        public IQueryable<SolicitudPurga> SolicitudesPurga => new[] { solicitud }.AsQueryable();
        public IQueryable<DocumentoPropuestoPurga> DocumentosPropuestosPurga =>
            new TestAsyncQueryable<DocumentoPropuestoPurga>(propuestos.AsQueryable());
        public IQueryable<FinDeVisitaDeTrabajador> FinesDeVisita => Array.Empty<FinDeVisitaDeTrabajador>().AsQueryable();

        public Task BorrarPerfilesTrabajadorAsync(
            Guid tenantId, IReadOnlyList<Guid> trabajadorIds, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<SolicitudPurga?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<SolicitudPurga?>(id == solicitud.Id ? solicitud : null);

        public void AgregarIncidencia(IncidenciaPurga incidencia) => Incidencias.Add(incidencia);
        public Task<bool> ExisteAbiertaAsync(TipoDatoPurgable tipoDato, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<SolicitudPurga>> ObtenerPendientesAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<SolicitudPurga>> ObtenerEjecutablesAsync(DateOnly hoy, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void Agregar(SolicitudPurga nueva) => throw new NotSupportedException();
        public Task<IReadOnlySet<Guid>> ConLoteDeArchivosAsync(IReadOnlyCollection<Guid> solicitudes, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public void AgregarTrabajadoresPropuestos(SolicitudPurga propuesta, IReadOnlyCollection<Guid> ids) =>
            throw new NotSupportedException();
        public Task<IReadOnlySet<Guid>> TrabajadoresPropuestosAsync(Guid tenantId, Guid solicitudId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public void AgregarDocumentosPropuestos(IEnumerable<DocumentoPropuestoPurga> nuevos) => throw new NotSupportedException();
    }

    private sealed class RegistroArchivosPendientesFalso : IRegistroArchivosPendientes, IBorradoArchivoPurga
    {
        public Task<Guid> VincularAsync(Guid tenantId, Guid solicitudId, Guid documentoId, string clave,
            int candidatos, int conArchivo, CancellationToken cancellationToken) => Task.FromResult(Guid.NewGuid());

        public Task<IReadOnlyList<ArchivoPurgaRegistrado>> LeerLoteAsync(
            Guid tenantId, Guid solicitudId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task<bool> BorrarSiLibreAsync(Guid tenantId, Guid solicitudId, Guid apunteId, string clave,
            Func<CancellationToken, Task> borrar, CancellationToken cancellationToken)
        {
            Claves.Should().Contain((tenantId, clave));
            await borrar(cancellationToken);
            return true;
        }

        public List<(Guid TenantId, string Clave)> Claves { get; } = [];

        public Task<bool> ReservarParaPurgaAsync(Guid tenantId, string clave, CancellationToken cancellationToken) =>
            Task.FromResult(Claves.Contains((tenantId, clave)));

        public Task ApuntarAsync(Guid tenantId, string clave, CancellationToken cancellationToken)
        {
            Claves.Add((tenantId, clave));
            return Task.CompletedTask;
        }
    }

    private sealed class AlmacenQueNoBorra : IFileStorageService
    {
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) =>
            Task.FromException(new IOException("persona@ejemplo.test"));

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}

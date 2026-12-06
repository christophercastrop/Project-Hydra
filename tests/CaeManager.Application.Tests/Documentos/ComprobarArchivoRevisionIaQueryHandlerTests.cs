using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Queries.ObtenerRevisionesIaPendientes;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// Lo que la pantalla Revisión IA pregunta antes de enseñar «Aceptar» (sin archivo visible no hay «Aceptar», decisión de
/// Chris, 2026-12-06): «sí» solo si la revisión está pendiente en la cola de quien pide (mismo rol efectivo y misma
/// Asignación de Cartera que el visor, <see cref="ObtenerRevisionIaParaVisorQueryHandlerTests"/>) y su archivo está en el
/// almacén. Fuera de alcance responde «no» aunque el archivo exista: la respuesta no dice si la revisión o el archivo
/// existen. El filtro de Tenant propietario (filtro global y RLS) no se observa con estos contextos en memoria.
/// </summary>
public class ComprobarArchivoRevisionIaQueryHandlerTests
{
    private sealed class Escenario
    {
        public DocumentosQueryContextFalso Documentos { get; } = new();
        public FileStorageServiceFalso Almacen { get; } = new();

        public ComprobarArchivoRevisionIaQueryHandler Handler(string? rol = "Administrador", AlcanceDatosServiceFalso? alcance = null) =>
            new(Documentos, alcance ?? new(), new CurrentUserServiceFalso(rol: rol), Almacen);

        /// <summary>Una revisión de un Documento con el archivo en el almacén, con una clave ausente o sin archivo.</summary>
        public RevisionIaDocumento Sembrar(
            Guid? trabajadorId = null, bool conArchivo = true, string? claveAusente = null, bool resuelta = false)
        {
            var archivoUrl = conArchivo
                ? Almacen.GuardarAsync(new MemoryStream("%PDF-1.4\n%%EOF"u8.ToArray()), "lectura.pdf").Result
                : claveAusente;
            var documento = trabajadorId is { } id
                ? Documento.DeTrabajador(id, Guid.NewGuid(), new(2026, 1, 1), VigenciaDocumento.NoCaduca, archivoUrl)
                : Documento.DeEmpresa(Guid.NewGuid(), Guid.NewGuid(), new(2026, 1, 1), VigenciaDocumento.NoCaduca, archivoUrl);
            Documentos.ListaDocumentos.Add(documento);
            var revision = RevisionIaDocumento.Crear(documento.Id, 60, null, null, null, null, "Revisar");
            if (resuelta) revision.Resolver();
            Documentos.ListaRevisionesIaDocumento.Add(revision);
            return revision;
        }
    }

    private static Task<bool> PedirAsync(ComprobarArchivoRevisionIaQueryHandler handler, Guid revisionId) =>
        handler.Handle(new ComprobarArchivoRevisionIaQuery(revisionId), default);

    [Fact]
    public async Task Con_el_archivo_en_el_almacen_responde_si()
    {
        var e = new Escenario();

        (await PedirAsync(e.Handler(), e.Sembrar().Id)).Should().BeTrue();
    }

    [Fact]
    public async Task Con_una_clave_que_el_almacen_no_tiene_o_sin_archivo_responde_no()
    {
        var e = new Escenario();

        (await PedirAsync(e.Handler(), e.Sembrar(conArchivo: false, claveAusente: "no-esta.pdf").Id)).Should().BeFalse();
        (await PedirAsync(e.Handler(), e.Sembrar(conArchivo: false).Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Fuera_de_la_Asignacion_de_Cartera_responde_no_aunque_el_archivo_exista()
    {
        var e = new Escenario();
        var deLaCartera = Guid.NewGuid();
        var dentro = e.Sembrar(trabajadorId: deLaCartera);
        var fuera = e.Sembrar(trabajadorId: Guid.NewGuid());
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [deLaCartera]);

        (await PedirAsync(e.Handler("GestorCae", cartera), fuera.Id)).Should().BeFalse("el Trabajador no está en su cartera");
        (await PedirAsync(e.Handler("GestorCae", cartera), dentro.Id)).Should().BeTrue("control: el de su cartera sí");
    }

    [Fact]
    public async Task Una_revision_resuelta_o_inexistente_responde_no()
    {
        var e = new Escenario();

        (await PedirAsync(e.Handler(), e.Sembrar(resuelta: true).Id)).Should().BeFalse();
        (await PedirAsync(e.Handler(), Guid.NewGuid())).Should().BeFalse();
    }

    [Theory]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task Un_rol_efectivo_sin_acceso_a_la_pantalla_o_sin_rol_responde_no(string? rol)
    {
        var e = new Escenario();

        (await PedirAsync(e.Handler(rol), e.Sembrar().Id)).Should().BeFalse();
    }

    /// <summary>Un fallo del almacén que no es «no existe» (memoria agotada, transitorio) no se disfraza de archivo ausente.</summary>
    [Fact]
    public async Task Un_fallo_transitorio_del_almacen_se_propaga()
    {
        var e = new Escenario();
        var revision = e.Sembrar();
        e.Almacen.ExcepcionAlAbrir = new PresupuestoMemoriaAgotadoException();

        await e.Handler().Invoking(h => PedirAsync(h, revision.Id)).Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
    }
}

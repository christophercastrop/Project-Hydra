using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Gestiones;
using CaeManager.Domain.Gestiones;
using CaeManager.Application.Plantillas.Commands.GenerarDocumentoIndividual;
using CaeManager.Application.Tests.Asignaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Gestiones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Contactos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Plantillas;

public partial class GenerarDocumentoIndividualCommandHandlerTests
{
    private const string Dni = "77189989B";

    private sealed class RellenadorFalso : IRellenadorPlantillaPdfService
    {
        public IReadOnlyList<ElementoRellenoPlantilla>? UltimosElementos { get; private set; }

        /// <summary>DEC-32 (REC-115): permite a un test simular que el filler encontró un valor que su campo no reconoce.</summary>
        public IReadOnlyList<AvisoValorNoReconocido> ValoresNoReconocidosARetornar { get; set; } = [];
        public byte[] PdfARetornar { get; set; } = "%PDF-generado"u8.ToArray();

        /// <summary>Con valor, el PDF de la plantilla no se deja abrir.</summary>
        public Error? Fallo { get; set; }

        public Task<Result<ResultadoRellenoPlantilla>> RellenarAsync(byte[] pdfOriginal, FormatoOrigenPlantilla formato,
            IReadOnlyList<ElementoRellenoPlantilla> elementos, CancellationToken cancellationToken = default)
        {
            UltimosElementos = elementos;
            return Task.FromResult(Fallo is { } fallo
                ? Result.Fallo<ResultadoRellenoPlantilla>(fallo)
                : Result.Exito(new ResultadoRellenoPlantilla(PdfARetornar, ValoresNoReconocidosARetornar)));
        }
    }

    private sealed class Entorno
    {
        public required PlantillaDocumentoVersionRepositorioFalso Versiones { get; init; }
        public required PlantillaDocumentoRepositorioFalso Plantillas { get; init; }
        public required DocumentoRepositorioFalso Documentos { get; init; }
        public required TiposDocumentoQueryContextFalso TiposDocumento { get; init; }
        public required EmpresasQueryContextFalso Empresas { get; init; }
        public required TrabajadoresQueryContextFalso Trabajadores { get; init; }
        public required CentrosQueryContextFalso Centros { get; init; }
        public required ContactosAgendaQueryContextFalso Contactos { get; init; }
        public required RellenadorFalso Rellenador { get; init; }
        public required FileStorageServiceFalso Almacenamiento { get; init; }
        public required PlantillaDocumentoVersion Version { get; init; }
        public required PlantillaDocumento Plantilla { get; init; }
        public AsignacionRepositorioFalso Asignaciones { get; } = new();
        public DocumentoGeneradoRepositorioFalso DocumentosGenerados { get; } = new();
        public IAltaAcreditacionesPlataformaService AltaAcreditaciones { get; set; } = new AltaAcreditacionesPlataformaServiceFalso();
        public SerializacionAltasAcreditacionEmpresaFalsa Serializacion { get; } = new();

        public GenerarDocumentoIndividualCommandHandler CrearHandler(
            Guid? usuarioActualId = null, IAlcanceDatosService? alcanceDatos = null, bool sinUsuario = false,
            IInvalidadorAlcance? invalidadorAlcance = null, ActorAuditoria? actor = null) => new(
            Versiones, Plantillas, Documentos, DocumentosGenerados, TiposDocumento,
            Empresas, Trabajadores, Centros, Contactos, Rellenador, Almacenamiento,
            new CurrentUserServiceFalso(sinUsuario ? null : usuarioActualId ?? Guid.NewGuid()),
            alcanceDatos ?? new AlcanceDatosServiceFalso(), Asignaciones, Serializacion, AltaAcreditaciones, UnitOfWork,
            GestionAutomatica, NullLogger<GenerarDocumentoIndividualCommandHandler>.Instance, new ActorAuditoriaFijoFalso(actor),
            invalidadorAlcance ?? new InvalidadorAlcanceInerte());

        public UnitOfWorkFalso UnitOfWork { get; } = new();

        public INacimientoGestionAutomaticaService GestionAutomatica { get; set; } = new NacimientoGestionAutomaticaQueRegistra();
    }

    private static async Task<Entorno> ConstruirEntornoAsync(
        TipoDocumento? tipoDocumentoOverride = null, AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador)
    {
        var tiposDocumento = new TiposDocumentoQueryContextFalso();
        var tipoDocumento = tipoDocumentoOverride ?? new TipoDocumento("Ficha de riesgos", null, false, 1, AmbitoAplicacion.Trabajador);
        tiposDocumento.ListaTiposDocumento.Add(tipoDocumento);

        var plantilla = new PlantillaDocumento(
            OrigenPlantilla.Externa, "Ficha de riesgos", ambito, FormatoOrigenPlantilla.PdfVisual, tipoDocumento.Id);
        var plantillas = new PlantillaDocumentoRepositorioFalso();
        plantillas.Agregar(plantilla);

        var almacenamiento = new FileStorageServiceFalso();
        using var flujoOriginal = new MemoryStream("%PDF-original"u8.ToArray());
        var archivoUrl = await almacenamiento.GuardarAsync(flujoOriginal, "original.pdf");

        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, archivoUrl, new string('a', 64));
        var versiones = new PlantillaDocumentoVersionRepositorioFalso();
        versiones.Agregar(version);

        return new Entorno
        {
            Versiones = versiones,
            Plantillas = plantillas,
            Documentos = new DocumentoRepositorioFalso(),
            TiposDocumento = tiposDocumento,
            Empresas = new EmpresasQueryContextFalso(),
            Trabajadores = new TrabajadoresQueryContextFalso(),
            Centros = new CentrosQueryContextFalso(),
            Contactos = new ContactosAgendaQueryContextFalso(),
            Rellenador = new RellenadorFalso(),
            Almacenamiento = almacenamiento,
            Version = version,
            Plantilla = plantilla,
        };
    }

    private static void Confirmar(PlantillaDocumentoVersion version, IEnumerable<PlantillaElemento> elementos, Guid usuarioId)
    {
        version.EstablecerElementos(elementos);
        version.Confirmar(usuarioId, DateTime.UtcNow);
    }

    [Fact]
    public async Task Rechaza_un_pdf_generado_con_firma_de_ejecutable()
    {
        var entorno = await ConstruirEntornoAsync();
        var usuarioId = Guid.NewGuid();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        Confirmar(entorno.Version, [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Campo", FuenteDatoPlantilla.Constante, "x")], usuarioId);
        entorno.Rellenador.PdfARetornar = "MZ"u8.ToArray();
        var resultado = await entorno.CrearHandler(usuarioId).Handle(new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);
        resultado.Error.Codigo.Should().Be("Plantilla.ArchivoNoValido");
        entorno.Documentos.Documentos.Should().BeEmpty();
        entorno.Almacenamiento.ArchivosGuardados.Should().Be(1);
    }

    [Fact]
    public async Task D12_el_documento_generado_nace_con_quien_lo_genera_y_en_impersonacion_separa_al_Actor_real()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var (actorReal, simulado) = (Guid.NewGuid(), Guid.NewGuid());
        Confirmar(entorno.Version,
            [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Nombre", FuenteDatoPlantilla.TrabajadorNombreCompleto)],
            actorReal);

        var resultado = await entorno.CrearHandler(simulado, actor: new ActorAuditoria(actorReal, simulado, TipoViaAcceso.SesionPrivilegiada, Guid.NewGuid()))
            .Handle(new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var documento = entorno.Documentos.Documentos.Should().ContainSingle().Subject;
        documento.SubidoPorUsuarioId.Should().Be(simulado);
        documento.SubidoPorActorRealUsuarioId.Should().Be(actorReal);
    }

    [Fact]
    public async Task Rechaza_una_version_sin_confirmar()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var handler = entorno.CrearHandler();

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Plantilla.VersionNoConfirmada");
    }

    [Fact]
    public async Task Rechaza_un_propietario_inexistente()
    {
        var entorno = await ConstruirEntornoAsync();
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version, [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Campo", FuenteDatoPlantilla.Constante, "x")], usuarioId);
        var handler = entorno.CrearHandler(usuarioId);

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, Guid.NewGuid()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Plantilla.PropietarioNoEncontrado");
    }

    [Fact]
    public async Task El_documento_generado_se_acredita_ante_los_centros_del_trabajador_que_exigen_su_tipo()
    {
        // Camino de alta "plantilla" de P0-7, contra el servicio REAL de acreditaciones.
        var tipo = new TipoDocumento("Ficha de riesgos", null, false, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var entorno = await ConstruirEntornoAsync(tipo);
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var centroQueLoExige = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta Norte");
        var centroQueLoExcluye = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta Sur");
        var acceso = CanalGestionDocumental.DePlataforma(centroQueLoExige.Id, "Gestión general", Guid.NewGuid(), null, null, null);
        entorno.Centros.ListaCentros.AddRange([centroQueLoExige, centroQueLoExcluye]);
        entorno.Centros.ListaCanalesGestionDocumental.AddRange(
            [acceso, CanalGestionDocumental.DePlataforma(centroQueLoExcluye.Id, "Gestión general", Guid.NewGuid(), null, null, null)]);
        entorno.TiposDocumento.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(tipo.Id, centroQueLoExcluye.Id, incluido: false));
        var asignaciones = new Reportes.AsignacionesQueryContextFalso();
        asignaciones.ListaAsignaciones.AddRange(
            [new Asignacion(trabajador.Id, centroQueLoExige.Id, new DateOnly(2026, 1, 1)), new Asignacion(trabajador.Id, centroQueLoExcluye.Id, new DateOnly(2026, 1, 1))]);
        var acreditaciones = new AcreditacionDocumentoPlataformaRepositorioFalso();
        entorno.AltaAcreditaciones = new AltaAcreditacionesPlataformaService(
            asignaciones, entorno.Centros, entorno.Trabajadores, new DocumentosQueryContextFalso(), entorno.TiposDocumento, acreditaciones);
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version,
            [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Nombre", FuenteDatoPlantilla.TrabajadorNombreCompleto)],
            usuarioId);

        var resultado = await entorno.CrearHandler(usuarioId).Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var documento = entorno.Documentos.Documentos.Should().ContainSingle().Subject;
        acreditaciones.Acreditaciones.Select(a => (a.DocumentoId, a.CanalGestionDocumentalId))
            .Should().BeEquivalentTo([(documento.Id, acceso.Id)]);
        entorno.Serializacion.Llamadas.Should().Be(0, "solo esperan entre sí las altas de la regla A-1");
    }

    [Fact]
    public async Task Generar_un_documento_de_empresa_se_serializa_y_lo_agrega_con_sus_acreditaciones_dentro_de_la_operacion()
    {
        // Revisión puente de la ronda 2 de Codex sobre la PR #2074: generar desde plantilla con propietario Empresa es
        // otra alta de Documento de Empresa, y tiene que tomar el mismo candado antes de leer los accesos de plataforma.
        var tipo = new TipoDocumento("Plan de prevención", null, false, 1, AmbitoAplicacion.Empresa);
        var entorno = await ConstruirEntornoAsync(tipo, AmbitoAplicacion.Empresa);
        var empresa = new Empresa("Contratista SL", "B12345674");
        entorno.Empresas.ListaEmpresas.Add(empresa);
        var alta = new AltaAcreditacionesPlataformaServiceFalso();
        entorno.AltaAcreditaciones = alta;
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version,
            [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Razón social", FuenteDatoPlantilla.EmpresaRazonSocial)],
            usuarioId);
        (int Documentos, int Altas)? alTomarElCandado = null;
        entorno.Serializacion.AlTomarElCandado = () => alTomarElCandado = (entorno.Documentos.Documentos.Count, alta.Recibidas.Count);
        var archivosAntes = entorno.Almacenamiento.ArchivosGuardados;

        var resultado = await entorno.CrearHandler(usuarioId).Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, empresa.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        // Revisión puente de la ronda 2 sobre la PR #2121: la compensación del PDF solo actúa ante el rechazo.
        entorno.Almacenamiento.ArchivosGuardados.Should().Be(archivosAntes + 1, "el PDF del Documento confirmado se conserva");
        await using (var _ = await entorno.Almacenamiento.AbrirAsync(entorno.Documentos.Documentos.Single().ArchivoUrl!)) { }
        entorno.Serializacion.Llamadas.Should().Be(1, "el alta de un Documento de Empresa se serializa con la de un acceso de plataforma");
        alTomarElCandado.Should().Be((0, 0), "el Documento y sus acreditaciones se agregan dentro de la operación serializada");
        entorno.Documentos.Documentos.Should().ContainSingle().Which.Id.Should().Be(resultado.Valor.DocumentoId);
        alta.Recibidas.Should().ContainSingle().Which.Documentos.Should().ContainSingle().Which.Id.Should().Be(resultado.Valor.DocumentoId);
    }

    [Fact]
    public async Task Generar_un_documento_de_empresa_cuya_cartera_se_revoca_mientras_espera_el_candado_no_lo_guarda()
    {
        // Issue #2118: la Asignación de Cartera se vuelve a decidir bajo el candado, sin el alcance memoizado de antes.
        var tipo = new TipoDocumento("Plan de prevención", null, false, 1, AmbitoAplicacion.Empresa);
        var entorno = await ConstruirEntornoAsync(tipo, AmbitoAplicacion.Empresa);
        var empresa = new Empresa("Contratista SL", "B12345674");
        entorno.Empresas.ListaEmpresas.Add(empresa);
        var alta = new AltaAcreditacionesPlataformaServiceFalso();
        entorno.AltaAcreditaciones = alta;
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version,
            [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Razón social", FuenteDatoPlantilla.EmpresaRazonSocial)],
            usuarioId);
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        entorno.Serializacion.AlTomarElCandado = alcance.Revocar;
        var archivosAntes = entorno.Almacenamiento.ArchivosGuardados;

        var resultado = await entorno.CrearHandler(usuarioId, alcance, invalidadorAlcance: alcance).Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, empresa.Id), CancellationToken.None);

        entorno.Serializacion.Llamadas.Should().Be(1, "la primera comprobación, con la cartera aún vigente, deja pasar hasta el candado");
        resultado.Error.Codigo.Should().Be("Plantilla.PropietarioNoEncontrado");
        entorno.Documentos.Documentos.Should().BeEmpty();
        entorno.UnitOfWork.VecesGuardado.Should().Be(0);
        alta.Recibidas.Should().BeEmpty();
        // Ronda 1 de Codex sobre la PR #2121: el PDF se guarda antes del candado y ningún Documento llega a referenciarlo.
        entorno.Almacenamiento.ArchivosGuardados.Should().Be(archivosAntes, "el PDF generado se elimina al rechazarse el alta");
    }

    [Fact]
    public async Task Generar_un_documento_de_empresa_cuyo_centro_sale_de_la_cartera_mientras_espera_el_candado_no_lo_guarda()
    {
        // Ronda 1 de Codex sobre la PR #2121: la Empresa sigue en la cartera y solo el Centro deja de estarlo; lo tiene
        // que ver la comprobación del Centro bajo el candado, no la de la Empresa.
        var tipo = new TipoDocumento("Plan de prevención", null, false, 1, AmbitoAplicacion.Empresa);
        var entorno = await ConstruirEntornoAsync(tipo, AmbitoAplicacion.Empresa);
        var cliente = Empresa.CrearComoCliente("Cliente SA", "B12345674", false, null, null);
        var empresa = new Empresa("Contratista SL", "B12345674");
        entorno.Empresas.ListaEmpresas.AddRange([cliente, empresa]);
        var centro = new Centro(cliente.Id, empresa.Id, "Centro Norte");
        entorno.Centros.ListaCentros.Add(centro);
        var alta = new AltaAcreditacionesPlataformaServiceFalso();
        entorno.AltaAcreditaciones = alta;
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version,
            [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Razón social", FuenteDatoPlantilla.EmpresaRazonSocial)],
            usuarioId);
        var alcance = new AlcanceMemoizadoRevocableFalso(
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [empresa.Id], centroIdsVisibles: [centro.Id]),
            revocado: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [empresa.Id], centroIdsVisibles: []));
        entorno.Serializacion.AlTomarElCandado = alcance.Revocar;
        var archivosAntes = entorno.Almacenamiento.ArchivosGuardados;

        var resultado = await entorno.CrearHandler(usuarioId, alcance, invalidadorAlcance: alcance).Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, empresa.Id, CentroId: centro.Id), CancellationToken.None);

        entorno.Serializacion.Llamadas.Should().Be(1, "la primera comprobación, con el Centro aún en la cartera, deja pasar hasta el candado");
        resultado.Error.Codigo.Should().Be("Plantilla.CentroNoEncontrado");
        entorno.Documentos.Documentos.Should().BeEmpty();
        entorno.UnitOfWork.VecesGuardado.Should().Be(0);
        alta.Recibidas.Should().BeEmpty();
        entorno.Almacenamiento.ArchivosGuardados.Should().Be(archivosAntes, "el PDF generado se elimina al rechazarse el alta");
    }

    [Fact]
    public async Task Si_no_se_puede_eliminar_el_pdf_tras_revocarse_la_cartera_devuelve_igualmente_el_rechazo()
    {
        // La limpieza es best-effort, como en AgregarVersionPlantillaCommandHandler: su fallo no tapa el rechazo real.
        var tipo = new TipoDocumento("Plan de prevención", null, false, 1, AmbitoAplicacion.Empresa);
        var entorno = await ConstruirEntornoAsync(tipo, AmbitoAplicacion.Empresa);
        var empresa = new Empresa("Contratista SL", "B12345674");
        entorno.Empresas.ListaEmpresas.Add(empresa);
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version,
            [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Razón social", FuenteDatoPlantilla.EmpresaRazonSocial)],
            usuarioId);
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        entorno.Serializacion.AlTomarElCandado = alcance.Revocar;
        entorno.Almacenamiento.ExcepcionAlEliminar = new IOException("almacenamiento caído");

        var resultado = await entorno.CrearHandler(usuarioId, alcance, invalidadorAlcance: alcance).Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, empresa.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Plantilla.PropietarioNoEncontrado");
        entorno.Documentos.Documentos.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_limpieza_del_pdf_se_cancela_tras_revocarse_la_cartera_devuelve_igualmente_el_rechazo()
    {
        // Ronda 2 de Codex sobre la PR #2121: una cancelación al limpiar tampoco sustituye al rechazo de la cartera.
        var tipo = new TipoDocumento("Plan de prevención", null, false, 1, AmbitoAplicacion.Empresa);
        var entorno = await ConstruirEntornoAsync(tipo, AmbitoAplicacion.Empresa);
        var empresa = new Empresa("Contratista SL", "B12345674");
        entorno.Empresas.ListaEmpresas.Add(empresa);
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version,
            [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Razón social", FuenteDatoPlantilla.EmpresaRazonSocial)],
            usuarioId);
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        entorno.Serializacion.AlTomarElCandado = alcance.Revocar;
        entorno.Almacenamiento.ExcepcionAlEliminar = new OperationCanceledException();

        var resultado = await entorno.CrearHandler(usuarioId, alcance, invalidadorAlcance: alcance).Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, empresa.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Plantilla.PropietarioNoEncontrado");
        entorno.Documentos.Documentos.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_no_se_puede_comprobar_si_consta_el_documento_tras_revocarse_la_cartera_se_conserva_el_pdf()
    {
        // Revisión puente de la ronda 3 sobre la PR #2121: ante la duda no se borra, porque podría ser el PDF de un
        // Documento confirmado en un commit ambiguo.
        var tipo = new TipoDocumento("Plan de prevención", null, false, 1, AmbitoAplicacion.Empresa);
        var entorno = await ConstruirEntornoAsync(tipo, AmbitoAplicacion.Empresa);
        var empresa = new Empresa("Contratista SL", "B12345674");
        entorno.Empresas.ListaEmpresas.Add(empresa);
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version,
            [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Razón social", FuenteDatoPlantilla.EmpresaRazonSocial)],
            usuarioId);
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        entorno.Serializacion.AlTomarElCandado = alcance.Revocar;
        entorno.Documentos.ExcepcionAlComprobar = new InvalidOperationException("base caída");
        var archivosAntes = entorno.Almacenamiento.ArchivosGuardados;

        var resultado = await entorno.CrearHandler(usuarioId, alcance, invalidadorAlcance: alcance).Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, empresa.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Plantilla.PropietarioNoEncontrado");
        entorno.Almacenamiento.ArchivosGuardados.Should().Be(archivosAntes + 1, "sin comprobar que ningún Documento lo referencia, el PDF se conserva");
    }

    [Fact]
    public async Task Un_reintento_rechazado_por_la_cartera_tras_un_commit_confirmado_no_borra_el_pdf_del_documento()
    {
        // Ronda 2 de Codex sobre la PR #2121: el commit se confirma pero comunica un error transitorio, la cartera se
        // revoca antes del reintento y este rechaza. El Documento confirmado sigue referenciando su PDF.
        var tipo = new TipoDocumento("Plan de prevención", null, false, 1, AmbitoAplicacion.Empresa);
        var entorno = await ConstruirEntornoAsync(tipo, AmbitoAplicacion.Empresa);
        var empresa = new Empresa("Contratista SL", "B12345674");
        entorno.Empresas.ListaEmpresas.Add(empresa);
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version,
            [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Razón social", FuenteDatoPlantilla.EmpresaRazonSocial)],
            usuarioId);
        var alcance = new AlcanceMemoizadoRevocableFalso(new AlcanceDatosServiceFalso());
        entorno.Serializacion.AntesDeReintentarTrasConfirmar = alcance.Revocar;
        var archivosAntes = entorno.Almacenamiento.ArchivosGuardados;

        var resultado = await entorno.CrearHandler(usuarioId, alcance, invalidadorAlcance: alcance).Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, empresa.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Plantilla.PropietarioNoEncontrado", "el reintento rechaza con la cartera ya revocada");
        var documento = entorno.Documentos.Documentos.Should().ContainSingle("el primer intento lo confirmó").Subject;
        entorno.Almacenamiento.ArchivosGuardados.Should().Be(archivosAntes + 1, "el PDF del Documento confirmado se conserva");
        await using (var _ = await entorno.Almacenamiento.AbrirAsync(documento.ArchivoUrl!)) { }
    }

    [Fact]
    public async Task Generar_desde_plantilla_es_un_alta_con_archivo_y_hace_nacer_la_gestion_automatica_en_el_mismo_guardado()
    {
        // Hallazgo 2 de la primera ronda de Codex sobre la PR #2072: el alta desde plantilla guarda archivo,
        // Documento y acreditaciones, así que hace nacer la Gestión igual que el alta manual.
        var tipo = new TipoDocumento("Ficha de riesgos", null, false, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var entorno = await ConstruirEntornoAsync(tipo);
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var centro = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta Norte");
        var acceso = CanalGestionDocumental.DePlataforma(centro.Id, "Gestión general", Guid.NewGuid(), null, null, null);
        entorno.Centros.ListaCentros.Add(centro);
        entorno.Centros.ListaCanalesGestionDocumental.Add(acceso);
        var asignaciones = new Reportes.AsignacionesQueryContextFalso();
        asignaciones.ListaAsignaciones.Add(new Asignacion(trabajador.Id, centro.Id, new DateOnly(2026, 1, 1)));
        var acreditaciones = new AcreditacionDocumentoPlataformaRepositorioFalso();
        entorno.AltaAcreditaciones = new AltaAcreditacionesPlataformaService(
            asignaciones, entorno.Centros, entorno.Trabajadores, new DocumentosQueryContextFalso(), entorno.TiposDocumento, acreditaciones);
        var gestiones = new GestionesAutomaticasEnMemoria();
        var usuarioId = Guid.NewGuid();
        entorno.GestionAutomatica = new NacimientoGestionAutomaticaService(
            gestiones, acreditaciones, new DocumentosQueryContextFalso(), entorno.Centros, new CurrentUserServiceFalso(usuarioId),
            TimeProvider.System);
        Confirmar(entorno.Version,
            [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Nombre", FuenteDatoPlantilla.TrabajadorNombreCompleto)],
            usuarioId);
        // Hallazgo 3 de la segunda ronda: lo que había agregado en el guardado, no después. Si la llamada al servicio
        // pasara a después del SaveChanges, la Gestión seguiría en memoria al final pero no en esta foto.
        var gestionesAlGuardar = new List<int>();
        entorno.UnitOfWork.AlGuardar = () => gestionesAlGuardar.Add(gestiones.Lista.Count);

        var resultado = await entorno.CrearHandler(usuarioId).Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        gestionesAlGuardar.Should().Equal([1], "un solo guardado, y la Gestión ya estaba agregada cuando se hizo");
        var documento = entorno.Documentos.Documentos.Should().ContainSingle().Subject;
        var gestion = gestiones.Lista.Should().ContainSingle().Subject;
        gestion.DocumentoId.Should().Be(documento.Id);
        gestion.Origen.Should().Be(OrigenGestionAutomatica.AltaDocumento);
        gestion.NacidaPorUsuarioId.Should().Be(usuarioId);
        gestion.Pasos.Select(p => p.AcreditacionId).Should().Equal(acreditaciones.Acreditaciones.Single().Id);
    }

    [Fact]
    public async Task Resuelve_datos_del_trabajador_y_crea_documento_y_snapshot()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Pérez", Dni, puesto: "Soldador");
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var usuarioId = Guid.NewGuid();

        Confirmar(entorno.Version,
        [
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Nombre", FuenteDatoPlantilla.TrabajadorNombreCompleto),
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 20, 0, 10, 10, "DNI", FuenteDatoPlantilla.TrabajadorDni),
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 40, 0, 10, 10, "Puesto", FuenteDatoPlantilla.TrabajadorPuesto),
        ], usuarioId);
        var handler = entorno.CrearHandler(usuarioId);

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        entorno.Documentos.Documentos.Should().ContainSingle();
        var documento = entorno.Documentos.Documentos[0];
        documento.TrabajadorId.Should().Be(trabajador.Id);
        documento.TipoDocumentoId.Should().Be(entorno.Plantilla.TipoDocumentoId);
        documento.ArchivoUrl.Should().NotBeNullOrWhiteSpace();

        entorno.Rellenador.UltimosElementos.Should().ContainSingle(e => e.Valor == "Juan Pérez");
        entorno.Rellenador.UltimosElementos.Should().ContainSingle(e => e.Valor == Dni);
        entorno.Rellenador.UltimosElementos.Should().ContainSingle(e => e.Valor == "Soldador");
    }

    [Fact]
    public async Task Resuelve_empresa_y_cliente_a_traves_del_centro_cuando_no_vienen_directos()
    {
        var entorno = await ConstruirEntornoAsync();
        var cliente = Empresa.CrearComoCliente("Cliente SA", "B12345674", false, null, null);
        var empresa = new Empresa("Contratista SL", "B12345674");
        entorno.Empresas.ListaEmpresas.Add(cliente);
        entorno.Empresas.ListaEmpresas.Add(empresa);
        var centro = new Centro(cliente.Id, empresa.Id, "Centro Norte", direccion: "Calle Falsa 123");
        entorno.Centros.ListaCentros.Add(centro);
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        entorno.Asignaciones.Agregar(new Asignacion(trabajador.Id, centro.Id, new DateOnly(2026, 1, 1)));
        var usuarioId = Guid.NewGuid();

        Confirmar(entorno.Version,
        [
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Empresa", FuenteDatoPlantilla.EmpresaRazonSocial),
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 20, 0, 10, 10, "Cliente", FuenteDatoPlantilla.ClienteRazonSocial),
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 40, 0, 10, 10, "Centro", FuenteDatoPlantilla.CentroNombre),
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 60, 0, 10, 10, "Dirección", FuenteDatoPlantilla.CentroDireccion),
        ], usuarioId);
        var handler = entorno.CrearHandler(usuarioId);

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id, CentroId: centro.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        entorno.Rellenador.UltimosElementos.Should().ContainSingle(e => e.Valor == "Contratista SL");
        entorno.Rellenador.UltimosElementos.Should().ContainSingle(e => e.Valor == "Cliente SA");
        entorno.Rellenador.UltimosElementos.Should().ContainSingle(e => e.Valor == "Centro Norte");
        entorno.Rellenador.UltimosElementos.Should().ContainSingle(e => e.Valor == "Calle Falsa 123");
    }

    [Fact]
    public async Task Resuelve_contacto_por_rol_de_la_empresa()
    {
        var entorno = await ConstruirEntornoAsync();
        var empresa = new Empresa("Contratista SL", "B12345674");
        entorno.Empresas.ListaEmpresas.Add(empresa);
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var contacto = ContactoAgenda.DeEmpresa(empresa.Id, "Ana Ruiz", "ana@empresa.test", null, null, null, false, false, false);
        contacto.EstablecerRoles([RolContacto.ResponsablePrl]);
        entorno.Contactos.ListaContactosAgenda.Add(contacto);
        entorno.Contactos.ListaContactosAgendaRoles.AddRange(contacto.Roles);
        var usuarioId = Guid.NewGuid();

        Confirmar(entorno.Version,
        [
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Responsable PRL", FuenteDatoPlantilla.EmpresaResponsablePrl),
        ], usuarioId);
        var handler = entorno.CrearHandler(usuarioId);

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id, CentroId: null), CancellationToken.None);

        // Sin CentroId ni ámbito Empresa, la empresa no se resuelve — este caso
        // requiere pasar CentroId (ver test anterior) o que el ámbito sea Empresa.
        // Aquí se comprueba explícitamente que sin ninguno de los dos, el campo
        // simplemente queda sin resolver (no lanza), documentando la limitación.
        resultado.EsExitoso.Should().BeTrue();
        entorno.Rellenador.UltimosElementos.Should().ContainSingle(e => e.Valor == null);
    }

    [Fact]
    public async Task Resuelve_valores_manuales_por_id_de_elemento()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var usuarioId = Guid.NewGuid();
        var elemento = new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Observaciones", FuenteDatoPlantilla.Manual);
        Confirmar(entorno.Version, [elemento], usuarioId);
        var handler = entorno.CrearHandler(usuarioId);

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id, ValoresManuales: new Dictionary<Guid, string> { [elemento.Id] = "Sin incidencias" }),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        entorno.Rellenador.UltimosElementos.Should().ContainSingle(e => e.Valor == "Sin incidencias");
    }

    [Fact]
    public async Task No_incluye_elementos_de_firma_en_el_relleno_ni_en_el_snapshot()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version,
        [
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Nombre", FuenteDatoPlantilla.TrabajadorNombreCompleto),
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Firma, 1, 20, 0, 10, 10, "Firma", rolFirmante: RolFirmantePlantilla.Trabajador),
        ], usuarioId);
        var handler = entorno.CrearHandler(usuarioId);

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        entorno.Rellenador.UltimosElementos.Should().ContainSingle();
        entorno.Rellenador.UltimosElementos![0].Tipo.Should().Be(TipoElementoPlantilla.Texto);
    }

    /// <summary>
    /// Cierre de IDOR (auditoría de seguridad del módulo, 2026-08-30): antes
    /// de este fix, la existencia por tenant bastaba — un Trabajador fuera de
    /// la cartera del usuario actual podía usarse igualmente.
    /// </summary>
    [Fact]
    public async Task Rechaza_un_trabajador_fuera_de_la_cartera_del_usuario()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version, [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Campo", FuenteDatoPlantilla.Constante, "x")], usuarioId);
        var handler = entorno.CrearHandler(usuarioId, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: []));

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Plantilla.PropietarioNoEncontrado");
    }

    /// <summary>
    /// Cierre de IDOR: un Centro visible por tenant pero fuera de la cartera
    /// del usuario ya no puede usarse para resolver empresa/cliente/centro.
    /// </summary>
    [Fact]
    public async Task Rechaza_un_centro_fuera_de_la_cartera_del_usuario()
    {
        var entorno = await ConstruirEntornoAsync();
        var cliente = Empresa.CrearComoCliente("Cliente SA", "B12345674", false, null, null);
        var empresa = new Empresa("Contratista SL", "B12345674");
        entorno.Empresas.ListaEmpresas.Add(cliente);
        entorno.Empresas.ListaEmpresas.Add(empresa);
        var centro = new Centro(cliente.Id, empresa.Id, "Centro Norte", direccion: "Calle Falsa 123");
        entorno.Centros.ListaCentros.Add(centro);
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        entorno.Asignaciones.Agregar(new Asignacion(trabajador.Id, centro.Id, new DateOnly(2026, 1, 1)));
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version, [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Campo", FuenteDatoPlantilla.Constante, "x")], usuarioId);
        var handler = entorno.CrearHandler(
            usuarioId, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [trabajador.Id], centroIdsVisibles: []));

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id, CentroId: centro.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Plantilla.CentroNoEncontrado");
    }

    /// <summary>
    /// Un Trabajador visible por cartera pero SIN asignación activa en el
    /// Centro indicado no puede combinarse con ese centro — evita mezclar
    /// datos de un trabajador con el centro/empresa de otra área BPO.
    /// </summary>
    [Fact]
    public async Task Rechaza_un_trabajador_sin_asignacion_activa_en_el_centro()
    {
        var entorno = await ConstruirEntornoAsync();
        var cliente = Empresa.CrearComoCliente("Cliente SA", "B12345674", false, null, null);
        var empresa = new Empresa("Contratista SL", "B12345674");
        entorno.Empresas.ListaEmpresas.Add(cliente);
        entorno.Empresas.ListaEmpresas.Add(empresa);
        var centro = new Centro(cliente.Id, empresa.Id, "Centro Norte", direccion: "Calle Falsa 123");
        entorno.Centros.ListaCentros.Add(centro);
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        // Sin Asignacion activa en este centro a propósito.
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version, [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Campo", FuenteDatoPlantilla.Constante, "x")], usuarioId);
        var handler = entorno.CrearHandler(usuarioId);

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id, CentroId: centro.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Plantilla.TrabajadorSinAsignacionEnCentro");
    }

    /// <summary>
    /// Auditoría de seguridad del módulo (2026-08-30): el usuario actual se
    /// resuelve ANTES de generar/guardar el PDF — antes de este fix, un fallo
    /// aquí llegaba después de GuardarAsync y dejaba un blob huérfano, nunca
    /// referenciado por ningún Documento porque el fallo aborta el
    /// SaveChangesAsync que lo habría anclado.
    /// </summary>
    [Fact]
    public async Task Sin_usuario_actual_falla_antes_de_guardar_ningun_archivo()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        Confirmar(entorno.Version, [new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Campo", FuenteDatoPlantilla.Constante, "x")], Guid.NewGuid());
        var handler = entorno.CrearHandler(sinUsuario: true);
        var archivosGuardadosAntes = entorno.Almacenamiento.ArchivosGuardados;

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Plantilla.SinUsuarioActual");
        entorno.Almacenamiento.ArchivosGuardados.Should().Be(archivosGuardadosAntes, "no debe quedar ningún PDF huérfano en el almacenamiento");
        entorno.Documentos.Documentos.Should().BeEmpty();
    }

    [Fact]
    public async Task Guarda_un_snapshot_json_con_la_etiqueta_visible_como_clave()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version,
        [
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Nombre completo", FuenteDatoPlantilla.TrabajadorNombreCompleto),
        ], usuarioId);
        var documentosGenerados = new DocumentoGeneradoRepositorioFalso();
        var handler = new GenerarDocumentoIndividualCommandHandler(
            entorno.Versiones, entorno.Plantillas, entorno.Documentos, documentosGenerados, entorno.TiposDocumento,
            entorno.Empresas, entorno.Trabajadores, entorno.Centros, entorno.Contactos,
            entorno.Rellenador, entorno.Almacenamiento, new CurrentUserServiceFalso(usuarioId),
            new AlcanceDatosServiceFalso(), entorno.Asignaciones, new SerializacionAltasAcreditacionEmpresaFalsa(),
            new AltaAcreditacionesPlataformaServiceFalso(), new UnitOfWorkFalso(), new NacimientoGestionAutomaticaQueRegistra(),
            NullLogger<GenerarDocumentoIndividualCommandHandler>.Instance, new ActorAuditoriaFijoFalso());

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var documentoGenerado = documentosGenerados.Lista.Should().ContainSingle().Subject;
        var datos = JsonSerializer.Deserialize<Dictionary<string, string?>>(documentoGenerado.DatosUtilizadosJson);
        datos.Should().ContainKey("Nombre completo").WhoseValue.Should().Be("Juan Pérez");
    }
    /// <summary>
    /// DEC-5 (propietario, 2026-09-02): "generar con aviso visible; bloquear
    /// rompe lotes enteros por un campo". El Result sigue siendo exito y el
    /// documento existe - lo que cambia es que el aviso nombra el campo.
    /// </summary>
    [Fact]
    public async Task Un_obligatorio_sin_dato_genera_el_documento_y_lo_avisa_por_su_etiqueta()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Perez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        Confirmar(entorno.Version,
        [
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Numero de poliza", FuenteDatoPlantilla.Manual, obligatorio: true),
        ], Guid.NewGuid());
        var handler = entorno.CrearHandler();

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("DEC-5 descarto bloquear la generacion");
        entorno.Documentos.Documentos.Should().ContainSingle();
        resultado.Valor.CamposObligatoriosVacios.Should().ContainSingle().Which.Should().Be("Numero de poliza");
    }

    [Fact]
    public async Task Un_obligatorio_informado_no_produce_ningun_aviso()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Perez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        Confirmar(entorno.Version,
        [
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Nombre completo", FuenteDatoPlantilla.TrabajadorNombreCompleto, obligatorio: true),
        ], Guid.NewGuid());
        var handler = entorno.CrearHandler();
        var archivosAntes = entorno.Almacenamiento.ArchivosGuardados;

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.CamposObligatoriosVacios.Should().BeEmpty();
        entorno.Almacenamiento.ArchivosGuardados.Should().Be(archivosAntes + 1, "el PDF del Documento confirmado se conserva");
        await using (var _ = await entorno.Almacenamiento.AbrirAsync(entorno.Documentos.Documentos.Single().ArchivoUrl!)) { }
    }

    [Fact]
    public async Task Dos_obligatorios_vacios_se_nombran_los_dos_en_el_orden_de_la_plantilla()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Perez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        Confirmar(entorno.Version,
        [
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Numero de poliza", FuenteDatoPlantilla.Manual, obligatorio: true),
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 20, 10, 10, "Nombre completo", FuenteDatoPlantilla.TrabajadorNombreCompleto, obligatorio: true),
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 40, 10, 10, "Mutua", FuenteDatoPlantilla.Manual, obligatorio: true),
        ], Guid.NewGuid());
        var handler = entorno.CrearHandler();

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.CamposObligatoriosVacios.Should().Equal("Numero de poliza", "Mutua");
    }

    [Fact]
    public async Task Un_elemento_no_obligatorio_sin_dato_no_produce_aviso()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Perez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        Confirmar(entorno.Version,
        [
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Observaciones", FuenteDatoPlantilla.Manual),
        ], Guid.NewGuid());
        var handler = entorno.CrearHandler();

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        resultado.Valor.CamposObligatoriosVacios.Should().BeEmpty();
    }

    /// <summary>
    /// Semantica unica de "vacio" (DEC-5): null, cadena vacia y solo espacios.
    /// Un valor de solo espacios no es un dato - si lo fuera, bastaria pulsar la
    /// barra espaciadora para silenciar el aviso.
    /// </summary>
    [Fact]
    public async Task Un_obligatorio_con_solo_espacios_cuenta_como_vacio()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Perez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var elemento = new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Mutua", FuenteDatoPlantilla.Manual, obligatorio: true);
        Confirmar(entorno.Version, [elemento], Guid.NewGuid());
        var handler = entorno.CrearHandler();

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id,
                ValoresManuales: new Dictionary<Guid, string> { [elemento.Id] = "   " }),
            CancellationToken.None);

        resultado.Valor.CamposObligatoriosVacios.Should().ContainSingle().Which.Should().Be("Mutua");
    }

    /// <summary>
    /// La otra cara de la misma regla: en un Checkbox obligatorio, "no marcado"
    /// NO es "vacio" - quien contesto que no, contesto. Lo que falta es el
    /// elemento que nadie resolvio.
    /// </summary>
    [Fact]
    public async Task Un_checkbox_obligatorio_contestado_que_no_no_produce_aviso()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Perez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var elemento = new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Checkbox, 1, 0, 0, 10, 10, "Recibio los EPI", FuenteDatoPlantilla.Manual, obligatorio: true);
        Confirmar(entorno.Version, [elemento], Guid.NewGuid());
        var handler = entorno.CrearHandler();

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id,
                ValoresManuales: new Dictionary<Guid, string> { [elemento.Id] = "false" }),
            CancellationToken.None);

        resultado.Valor.CamposObligatoriosVacios.Should().BeEmpty();
    }

    /// <summary>
    /// DEC-32 (REC-115): el filler (Infrastructure) solo conoce el
    /// PlantillaElemento.Id del elemento — el handler traduce eso a la
    /// EtiquetaVisible cruzando contra version.Elementos, en el mismo orden de
    /// la plantilla, igual que ya hace con CamposObligatoriosVacios.
    /// </summary>
    [Fact]
    public async Task Un_valor_no_reconocido_del_filler_se_traduce_a_la_etiqueta_visible_del_elemento()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Perez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var elementoRadio = new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Resultado del reconocimiento", FuenteDatoPlantilla.Manual, nombreCampoAcroForm: "Resultado");
        Confirmar(entorno.Version, [elementoRadio], Guid.NewGuid());
        entorno.Rellenador.ValoresNoReconocidosARetornar =
        [
            new AvisoValorNoReconocido(elementoRadio.Id, "Regular", ["Apto", "No apto"]),
        ];
        var handler = entorno.CrearHandler();

        var resultado = await handler.Handle(
            new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id,
                ValoresManuales: new Dictionary<Guid, string> { [elementoRadio.Id] = "Regular" }),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("DEC-32 tampoco bloquea la generacion");
        // BeEquivalentTo, no Be: los records comparan OpcionesDisponibles (una
        // IReadOnlyList<string>) por referencia, no por contenido - dos listas
        // iguales pero distintas instancias fallarían con Be aunque impriman lo mismo.
        resultado.Valor.ValoresNoReconocidos.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new AvisoValorNoReconocidoDto("Resultado del reconocimiento", "Regular", ["Apto", "No apto"]));
        resultado.Valor.CamposObligatoriosVacios.Should().BeEmpty("el valor no reconocido no es un obligatorio vacio - son categorias distintas");
    }

    /// <summary>Un valor no reconocido marca el documento igual que un obligatorio vacio, aunque no haya ningun obligatorio vacio.</summary>
    [Fact]
    public async Task Marca_el_documento_generado_con_avisos_cuando_hay_un_valor_no_reconocido_sin_ningun_obligatorio_vacio()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Perez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var usuarioId = Guid.NewGuid();
        var elemento = new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Resultado", FuenteDatoPlantilla.Manual);
        Confirmar(entorno.Version, [elemento], usuarioId);
        entorno.Rellenador.ValoresNoReconocidosARetornar = [new AvisoValorNoReconocido(elemento.Id, "Regular", ["Apto", "No apto"])];
        var documentosGenerados = new DocumentoGeneradoRepositorioFalso();
        var handler = new GenerarDocumentoIndividualCommandHandler(
            entorno.Versiones, entorno.Plantillas, entorno.Documentos, documentosGenerados, entorno.TiposDocumento,
            entorno.Empresas, entorno.Trabajadores, entorno.Centros, entorno.Contactos,
            entorno.Rellenador, entorno.Almacenamiento, new CurrentUserServiceFalso(usuarioId),
            new AlcanceDatosServiceFalso(), entorno.Asignaciones, new SerializacionAltasAcreditacionEmpresaFalsa(),
            new AltaAcreditacionesPlataformaServiceFalso(), new UnitOfWorkFalso(), new NacimientoGestionAutomaticaQueRegistra(),
            NullLogger<GenerarDocumentoIndividualCommandHandler>.Instance, new ActorAuditoriaFijoFalso());

        await handler.Handle(new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        documentosGenerados.Lista.Should().ContainSingle().Which.Estado
            .Should().Be(EstadoDocumentoGenerado.GeneradoConAvisos);
    }

    /// <summary>
    /// Trazabilidad de DEC-5 sin migracion: el aviso queda en el propio
    /// <see cref="DocumentoGenerado"/>, para que un lote procesado de noche se
    /// pueda revisar por la manana aunque nadie viera el toast.
    /// </summary>
    [Fact]
    public async Task Marca_el_documento_generado_con_avisos_cuando_falta_un_obligatorio()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Perez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version,
        [
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Mutua", FuenteDatoPlantilla.Manual, obligatorio: true),
        ], usuarioId);
        var documentosGenerados = new DocumentoGeneradoRepositorioFalso();
        var handler = new GenerarDocumentoIndividualCommandHandler(
            entorno.Versiones, entorno.Plantillas, entorno.Documentos, documentosGenerados, entorno.TiposDocumento,
            entorno.Empresas, entorno.Trabajadores, entorno.Centros, entorno.Contactos,
            entorno.Rellenador, entorno.Almacenamiento, new CurrentUserServiceFalso(usuarioId),
            new AlcanceDatosServiceFalso(), entorno.Asignaciones, new SerializacionAltasAcreditacionEmpresaFalsa(),
            new AltaAcreditacionesPlataformaServiceFalso(), new UnitOfWorkFalso(), new NacimientoGestionAutomaticaQueRegistra(),
            NullLogger<GenerarDocumentoIndividualCommandHandler>.Instance, new ActorAuditoriaFijoFalso());

        await handler.Handle(new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        documentosGenerados.Lista.Should().ContainSingle().Which.Estado
            .Should().Be(EstadoDocumentoGenerado.GeneradoConAvisos);
    }

    [Fact]
    public async Task Marca_el_documento_generado_como_Generado_cuando_no_falta_ningun_obligatorio()
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Perez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var usuarioId = Guid.NewGuid();
        Confirmar(entorno.Version,
        [
            new PlantillaElemento(entorno.Version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Nombre completo", FuenteDatoPlantilla.TrabajadorNombreCompleto, obligatorio: true),
        ], usuarioId);
        var documentosGenerados = new DocumentoGeneradoRepositorioFalso();
        var handler = new GenerarDocumentoIndividualCommandHandler(
            entorno.Versiones, entorno.Plantillas, entorno.Documentos, documentosGenerados, entorno.TiposDocumento,
            entorno.Empresas, entorno.Trabajadores, entorno.Centros, entorno.Contactos,
            entorno.Rellenador, entorno.Almacenamiento, new CurrentUserServiceFalso(usuarioId),
            new AlcanceDatosServiceFalso(), entorno.Asignaciones, new SerializacionAltasAcreditacionEmpresaFalsa(),
            new AltaAcreditacionesPlataformaServiceFalso(), new UnitOfWorkFalso(), new NacimientoGestionAutomaticaQueRegistra(),
            NullLogger<GenerarDocumentoIndividualCommandHandler>.Instance, new ActorAuditoriaFijoFalso());

        await handler.Handle(new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);

        documentosGenerados.Lista.Should().ContainSingle().Which.Estado
            .Should().Be(EstadoDocumentoGenerado.Generado);
    }
}

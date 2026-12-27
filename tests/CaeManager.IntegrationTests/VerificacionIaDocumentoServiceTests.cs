using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Documentos.Verificacion;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests;

/// <summary>
/// VerificacionIaDocumentoService (Issue #19) depende de IApplicationDbContext
/// para leer el Documento/TipoDocumento reales — se prueba contra SQLite real,
/// mismo criterio que DeteccionTrabajadoresServiceTests. La lectura por IA en
/// sí (Anthropic) se sustituye por un fake determinista.
/// </summary>
public class VerificacionIaDocumentoServiceTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private CaeManagerDbContext _dbContext = null!;
    private Empresa _empresa = null!;
    private TipoDocumento _tipoApto = null!;
    private TenantActualAmbiental _tenantActual = null!;

    public async Task InitializeAsync()
    {
        _tenantActual = new TenantActualAmbiental { TenantId = TenantSeedData.IdPorDefecto };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(_tenantActual))
            .Options;

        _dbContext = new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), _tenantActual);
        await _dbContext.Database.MigrateAsync();

        _empresa = new Empresa("Ibertec S.A.");
        _dbContext.Empresas.Add(_empresa);

        _tipoApto = await _dbContext.TiposDocumento.FirstAsync(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador);
        _tipoApto.EstablecerLecturaIaActiva(true);
        _tipoApto.EstablecerVerificacionIaActiva(true);

        await _dbContext.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _dbContext.Database.EnsureDeletedAsync();
        await _dbContext.DisposeAsync();
    }

    private VerificacionIaDocumentoService CrearServicio(IExtraccionMetadatosDocumentoIaService extraccion, IFileStorageService? almacenamiento = null, ITransaccionDocumentoBloqueado? transaccion = null) =>
        new(_dbContext, _dbContext, _dbContext, _dbContext, almacenamiento ?? new AlmacenamientoFalso(), extraccion,
            new RevisionIaDocumentoRepository(_dbContext),
            new InstruccionTratamientoIaSiempreHabilitada(), _tenantActual,
            transaccion ?? new TransaccionDocumentoBloqueado(_dbContext, _tenantActual), _dbContext,
            new CaeManager.Application.Common.PresupuestoMemoriaDocumentos(Microsoft.Extensions.Options.Options.Create(new CaeManager.Application.Common.OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System));

    private static EncargoVerificacionIa Encargo(Documento documento) => new(documento.Id, DateTime.UtcNow, documento.Version);

    private Trabajador CrearTrabajador() => Trabajador.DeEmpresa(_empresa.Id, "Alvaro", "Sanchez Martin", "77189989B");

    [Fact]
    public async Task Genera_una_revision_pendiente_cuando_la_confianza_es_baja()
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var extraido = new MetadatosDocumentoExtraidosDto("Apto médico", fechaEmision, null, true, 62, "Escaneado con baja resolución", ContrasteLimpio(fechaEmision));
        var servicio = CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido)));

        await servicio.ProcesarDocumentoAsync(Encargo(documento));

        var revisiones = await _dbContext.RevisionesIaDocumento.Where(r => r.DocumentoId == documento.Id).ToListAsync();
        revisiones.Should().ContainSingle();
        revisiones[0].ConfianzaGeneral.Should().Be(62);
        revisiones[0].Motivo.Should().Contain("Confianza baja");
        revisiones[0].Resuelta.Should().BeFalse();
    }

    [Fact]
    public async Task Genera_una_revision_cuando_la_fecha_detectada_no_coincide()
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var extraido = new MetadatosDocumentoExtraidosDto(_tipoApto.Nombre, fechaEmision.AddDays(-30), null, true, 99, null, ContrasteLimpio(fechaEmision.AddDays(-30)));
        var servicio = CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido)));

        await servicio.ProcesarDocumentoAsync(Encargo(documento));

        var revisiones = await _dbContext.RevisionesIaDocumento.Where(r => r.DocumentoId == documento.Id).ToListAsync();
        revisiones.Should().ContainSingle();
        revisiones[0].Motivo.Should().Contain("no coincide");
    }

    [Theory]
    [InlineData(99)]
    [InlineData(62)]
    public async Task Repetir_la_operacion_tras_un_commit_ambiguo_no_duplica_lo_escrito(int confianza)
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var extraido = new MetadatosDocumentoExtraidosDto(_tipoApto.Nombre, fechaEmision, null, true, confianza, null, ContrasteLimpio(fechaEmision));
        var servicio = CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido)),
            transaccion: new TransaccionQueRepiteTrasConfirmar(documento.Version));

        var descarte = await servicio.ProcesarDocumentoAsync(Encargo(documento));

        descarte.Should().BeNull("la repetición ve que lo suyo ya está escrito, no lo confunde con una decisión ajena");
        var escritos = await _dbContext.AprobacionesDocumento.CountAsync(a => a.DocumentoId == documento.Id)
            + await _dbContext.RevisionesIaDocumento.CountAsync(r => r.DocumentoId == documento.Id);
        escritos.Should().Be(1);
    }

    [Fact]
    public async Task Genera_revision_para_confirmacion_cuando_todo_coincide_con_alta_confianza()
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var extraido = new MetadatosDocumentoExtraidosDto(
            _tipoApto.Nombre, fechaEmision, null, true, 99, null, ContrasteLimpio(fechaEmision),
            NombreTitularDetectado: trabajador.NombreCompleto.ToUpperInvariant());
        var servicio = CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido)));

        await servicio.ProcesarDocumentoAsync(Encargo(documento));

        var revisiones = await _dbContext.RevisionesIaDocumento.Where(r => r.DocumentoId == documento.Id).ToListAsync();
        revisiones.Should().ContainSingle();
        revisiones[0].Resuelta.Should().BeFalse();
        revisiones[0].Motivo.Should().Contain("confirmación humana");
        revisiones[0].TieneAlertaDeterminista.Should().BeFalse();
        revisiones[0].TieneTitularCotejado.Should().BeTrue("el nombre leído es el del Trabajador, leído de la base de datos");
        revisiones[0].TipoDetectado.Should().Be(_tipoApto.Nombre);
        revisiones[0].ConfianzaGeneral.Should().Be(99);
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
    }

    /// <summary>Alerta de titular contra la base de datos (caso C1 del piloto): el nombre leído es el de otra persona.</summary>
    [Fact]
    public async Task El_nombre_de_otra_persona_deja_la_alerta_de_titular_y_sin_marca()
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var extraido = new MetadatosDocumentoExtraidosDto(
            _tipoApto.Nombre, fechaEmision, null, true, 99, null, ContrasteLimpio(fechaEmision), NombreTitularDetectado: "Hans Beispiel");
        await CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido))).ProcesarDocumentoAsync(Encargo(documento));

        var revision = await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.DocumentoId == documento.Id);
        revision.Motivo.Should().Contain(MotivosRevisionIa.TitularNoCoincide);
        revision.TieneTitularCotejado.Should().BeFalse();
    }

    /// <summary>Alerta de empleador contra la base de datos: la Empresa del Trabajador sale de su ficha.</summary>
    [Theory]
    [InlineData(null, false, false)]
    [InlineData("Otra Empresa Distinta S.L.", false, true)]
    [InlineData(null, true, false)]
    public async Task El_empleador_leido_se_coteja_con_la_empresa_del_trabajador(string? nombre, bool elDeLaFicha, bool alerta)
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var extraido = new MetadatosDocumentoExtraidosDto(
            _tipoApto.Nombre, fechaEmision, null, true, 99, null, ContrasteLimpio(fechaEmision),
            NombreTitularDetectado: trabajador.NombreCompleto,
            NombreEmpleadorDetectado: elDeLaFicha ? _empresa.RazonSocial.ToUpperInvariant() : nombre);
        await CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido))).ProcesarDocumentoAsync(Encargo(documento));

        var revision = await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.DocumentoId == documento.Id);
        revision.TieneAlertaDeterminista.Should().Be(alerta);
        revision.Motivo.Contains(MotivosRevisionIa.EmpleadorNoCoincide).Should().Be(alerta);
        revision.TieneTitularCotejado.Should().BeTrue("la alerta de titular no cambia");
    }

    /// <summary>
    /// La Empresa del Trabajador también puede ser una subcontrata, y su CIF decide aunque el documento lleve otro nombre: sin
    /// la subcontrata o sin el CIF de la ficha, cada caso dejaría la alerta.
    /// </summary>
    [Theory]
    [InlineData(true, "REFORMAS SUR SL", null)]
    [InlineData(false, "Marca Comercial", "B10380186")]
    public async Task El_empleador_leido_coincide_con_la_subcontrata_o_por_el_cif_de_la_ficha(
        bool deSubcontrata, string nombre, string? identificador)
    {
        var empresa = deSubcontrata
            ? Empresa.CrearComoSubcontrata("Reformas Sur, S.L.", "B10380186", "Estandar")
            : new Empresa("Reformas Sur, S.L.", "B10380186");
        _dbContext.Empresas.Add(empresa);
        var trabajador = deSubcontrata
            ? Trabajador.DeSubcontrata(empresa.Id, "Alvaro", "Sanchez Martin", "77189989B")
            : Trabajador.DeEmpresa(empresa.Id, "Alvaro", "Sanchez Martin", "77189989B");
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var extraido = new MetadatosDocumentoExtraidosDto(
            _tipoApto.Nombre, fechaEmision, null, true, 99, null, ContrasteLimpio(fechaEmision),
            NombreTitularDetectado: trabajador.NombreCompleto,
            NombreEmpleadorDetectado: nombre, IdentificadorEmpleadorDetectado: identificador);
        await CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido))).ProcesarDocumentoAsync(Encargo(documento));

        var revision = await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.DocumentoId == documento.Id);
        revision.TieneAlertaDeterminista.Should().BeFalse(revision.Motivo);
    }

    /// <summary>Caso C7 del piloto contra la base de datos: sin nombre leído no hay prueba de titular.</summary>
    [Fact]
    public async Task Sin_nombre_leido_la_revision_lleva_la_alerta_de_titular()
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();
        var extraido = new MetadatosDocumentoExtraidosDto(_tipoApto.Nombre, fechaEmision, null, true, 99, null, ContrasteLimpio(fechaEmision));
        var servicio = CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido)));

        await servicio.ProcesarDocumentoAsync(Encargo(documento));

        var revisiones = await _dbContext.RevisionesIaDocumento.Where(r => r.DocumentoId == documento.Id).ToListAsync();
        revisiones.Should().ContainSingle();
        revisiones[0].Motivo.Should().Contain(MotivosRevisionIa.TitularNoLeido);
        revisiones[0].TieneTitularCotejado.Should().BeFalse();
        revisiones[0].TipoDetectado.Should().Be(_tipoApto.Nombre);
        revisiones[0].ConfianzaGeneral.Should().Be(99);
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task El_tipo_detectado_se_coteja_tambien_con_los_alias_guardados_en_base_de_datos()
    {
        _tipoApto.EstablecerAliases(["Titulo impreso alternativo"]);
        await _dbContext.SaveChangesAsync();

        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var extraido = new MetadatosDocumentoExtraidosDto("Titulo impreso alternativo", fechaEmision, null, true, 99, null, ContrasteLimpio(fechaEmision));
        var servicio = CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido)));

        await servicio.ProcesarDocumentoAsync(Encargo(documento));

        var revision = await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.DocumentoId == documento.Id);
        revision.Motivo.Should().NotContain("tipo detectado", "el alias del catálogo cuenta como coincidencia");
    }

    [Fact]
    public async Task Vincula_la_auditoria_y_espera_la_decision_humana()
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        var auditoria = AuditoriaExtraccionIa.Crear(
            new string('a', AuditoriaExtraccionIa.LongitudHash), "Apto médico", "anthropic", 800,
            null, 0.01m, 1, 99, null, documento.Id);
        // Otra ejecución del mismo trabajo, dado por estancado, falló después de empezar esta.
        var deOtraEjecucion = AuditoriaExtraccionIa.Reservar(
            new string('a', AuditoriaExtraccionIa.LongitudHash), "Apto médico", documento.Id);
        deOtraEjecucion.Conceder(auditoria.CreadaEnUtc.AddMinutes(1));
        deOtraEjecucion.Completar(new DesenlaceLecturaIa(AuditoriaExtraccionIa.ProveedorNinguno, 800, null, null, Incidencias: "Fallo controlado"));
        _dbContext.AuditoriasExtraccionIa.AddRange(auditoria, deOtraEjecucion);
        await _dbContext.SaveChangesAsync();

        var extraido = new MetadatosDocumentoExtraidosDto(_tipoApto.Nombre, fechaEmision, null, true, 99, null, ContrasteLimpio(fechaEmision),
            AuditoriaId: auditoria.Id);
        var servicio = CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido)));

        await servicio.ProcesarDocumentoAsync(Encargo(documento));

        var auditoriaActualizada = await _dbContext.AuditoriasExtraccionIa.SingleAsync(a => a.Id == auditoria.Id);
        auditoriaActualizada.DecisionHumana.Should().BeNull();
        (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.DocumentoId == documento.Id)).AuditoriaExtraccionIaId.Should().Be(auditoria.Id);
        auditoriaActualizada.UsuarioDecisionId.Should().BeNull();
        auditoriaActualizada.FechaDecisionUtc.Should().BeNull();
    }

    /// <summary>
    /// Inyección de prompt con un modelo que obedece: todo lo que dice el modelo
    /// es favorable (tipo, fecha que coincide, firma, confianza 99), pero el
    /// contraste determinista ha visto en el texto órdenes dirigidas al modelo o
    /// un «no apto». Ninguna de las dos lecturas puede cerrar el documento sola.
    /// </summary>
    [Theory]
    [InlineData(true, false, "dirigido al sistema de lectura")]
    [InlineData(false, true, "no apto")]
    public async Task Revisa_en_vez_de_aprobar_cuando_el_contraste_ve_una_inyeccion_o_un_no_apto(
        bool dirigidoAlModelo, bool noApto, string motivoEsperado)
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var extraido = new MetadatosDocumentoExtraidosDto(
            _tipoApto.Nombre, fechaEmision, null, true, 99, null,
            new ContrasteTextoDocumentoDto(dirigidoAlModelo, noApto, [fechaEmision]));
        var servicio = CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido)));

        await servicio.ProcesarDocumentoAsync(Encargo(documento));

        var revisiones = await _dbContext.RevisionesIaDocumento.Where(r => r.DocumentoId == documento.Id).ToListAsync();
        revisiones.Should().ContainSingle();
        revisiones[0].Motivo.Should().Contain(motivoEsperado);
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
    }

    private static ContrasteTextoDocumentoDto ContrasteLimpio(DateOnly fechaEnElTexto) => new(false, false, [fechaEnElTexto]);

    /// <summary>
    /// El agujero que cerró este incremento: con confianza alta, las tres
    /// reglas anteriores exigían que el dato EXISTIERA para poder discrepar,
    /// así que una extracción que no determinaba ni fecha ni firma devolvía
    /// cero motivos y el documento quedaba aprobado automáticamente. Cuanto
    /// menos entendía la IA el archivo, más fácil lo aprobaba.
    /// </summary>
    [Theory]
    [InlineData(false, true, "No se pudo verificar la fecha de emisión")]
    [InlineData(true, false, "No hay evidencia de firma")]
    [InlineData(false, false, "No se pudo verificar la fecha de emisión")]
    public async Task Revisa_en_vez_de_aprobar_cuando_falta_la_evidencia_pese_a_la_confianza_alta(
        bool hayFecha, bool hayFirma, string motivoEsperado)
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var extraido = new MetadatosDocumentoExtraidosDto(
            _tipoApto.Nombre,
            hayFecha ? fechaEmision : null,
            null,
            hayFirma ? true : null,
            99,
            null,
            ContrasteLimpio(fechaEmision));
        var servicio = CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido)));

        await servicio.ProcesarDocumentoAsync(Encargo(documento));

        var revisiones = await _dbContext.RevisionesIaDocumento.Where(r => r.DocumentoId == documento.Id).ToListAsync();
        revisiones.Should().ContainSingle("la ausencia de evidencia no puede cerrar un documento sin que lo mire nadie");
        revisiones[0].Motivo.Should().Contain(motivoEsperado);

        var aprobaciones = await _dbContext.AprobacionesDocumento.Where(a => a.DocumentoId == documento.Id).ToListAsync();
        aprobaciones.Should().BeEmpty();
    }

    /// <summary>
    /// TieneFirma == null y TieneFirma == false llevan al mismo sitio: "no se
    /// sabe si hay firma" y "no hay firma" son ambos ausencia de prueba de
    /// firma. Antes solo el segundo generaba revisión.
    /// </summary>
    [Fact]
    public async Task Trata_la_firma_desconocida_igual_que_la_firma_ausente()
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var extraido = new MetadatosDocumentoExtraidosDto(_tipoApto.Nombre, fechaEmision, null, null, 99, null, ContrasteLimpio(fechaEmision));
        var servicio = CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido)));

        await servicio.ProcesarDocumentoAsync(Encargo(documento));

        var revisiones = await _dbContext.RevisionesIaDocumento.Where(r => r.DocumentoId == documento.Id).ToListAsync();
        revisiones.Should().ContainSingle();
        revisiones[0].TieneFirmaDetectada.Should().BeNull("la revisión conserva que el dato era desconocido, no lo convierte en un 'no'");
    }

    /// <summary>
    /// Una respuesta sin tipo es una respuesta que no identificó el documento
    /// — típicamente un archivo ilegible o una respuesta truncada del
    /// proveedor. No puede contar como éxito.
    /// </summary>
    [Fact]
    public async Task Revisa_cuando_el_modelo_no_determina_el_tipo_del_documento()
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var extraido = new MetadatosDocumentoExtraidosDto(null, fechaEmision, null, true, 99, null, ContrasteLimpio(fechaEmision));
        var servicio = CrearServicio(new ExtraccionIaFalsa(Result.Exito(extraido)));

        await servicio.ProcesarDocumentoAsync(Encargo(documento));

        var revisiones = await _dbContext.RevisionesIaDocumento.Where(r => r.DocumentoId == documento.Id).ToListAsync();
        revisiones.Should().ContainSingle();
        revisiones[0].Motivo.Should().Contain("No se pudo determinar el tipo real del documento");
    }

    [Fact]
    public async Task No_hace_nada_si_el_tipo_de_documento_no_tiene_verificacion_activa()
    {
        _tipoApto.EstablecerVerificacionIaActiva(false);
        await _dbContext.SaveChangesAsync();

        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var servicioLlamado = false;
        var servicio = CrearServicio(new ExtraccionIaFalsaConSenal(() => servicioLlamado = true));

        var descarte = await servicio.ProcesarDocumentoAsync(Encargo(documento));

        descarte.Should().Contain("no tiene activa la lectura con IA o la verificación");
        servicioLlamado.Should().BeFalse();
        (await _dbContext.RevisionesIaDocumento.AnyAsync(r => r.DocumentoId == documento.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task No_duplica_si_ya_hay_una_revision_pendiente_para_el_mismo_documento()
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var fechaEmision = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, fechaEmision, VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        _dbContext.RevisionesIaDocumento.Add(RevisionIaDocumento.Crear(documento.Id, 50, null, null, null, null, "Confianza baja (50%)"));
        await _dbContext.SaveChangesAsync();

        var servicioLlamado = false;
        var servicio = CrearServicio(new ExtraccionIaFalsaConSenal(() => servicioLlamado = true));

        var descarte = await servicio.ProcesarDocumentoAsync(Encargo(documento));

        descarte.Should().Contain("ya tenía una revisión");
        servicioLlamado.Should().BeFalse();
        (await _dbContext.RevisionesIaDocumento.CountAsync(r => r.DocumentoId == documento.Id)).Should().Be(1);
    }

    /// <summary>
    /// D3: un archivo que ya no existe (IFileStorageService.AbrirAsync lo
    /// normaliza siempre a FileNotFoundException, ver DiskFileStorageService)
    /// es un fallo real y determinista — debe lanzar SIN envolver, para que
    /// ProcesadorAnalisisDocumentoHostedService lo reconozca como "no
    /// reintentable" (RegistrarFalloDefinitivo) en vez de gastar 3 intentos
    /// en algo que no puede cambiar de resultado.
    /// </summary>
    [Fact]
    public async Task Lanza_FileNotFoundException_sin_envolver_si_el_archivo_no_existe()
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var servicio = CrearServicio(new ExtraccionIaFalsaConSenal(() => { }), new AlmacenamientoQueFalla());

        await Assert.ThrowsAsync<FileNotFoundException>(() => servicio.ProcesarDocumentoAsync(Encargo(documento)));

        (await _dbContext.RevisionesIaDocumento.AnyAsync(r => r.DocumentoId == documento.Id)).Should().BeFalse();
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
    }

    /// <summary>
    /// D3: un fallo de apertura que NO es "el archivo no existe" (red, backend
    /// de almacenamiento caído...) puede ser transitorio, así que se envuelve
    /// y se deja como reintentable — a diferencia del caso anterior.
    /// </summary>
    [Fact]
    public async Task Envuelve_en_InvalidOperationException_si_falla_la_apertura_por_otra_razon()
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var servicio = CrearServicio(new ExtraccionIaFalsaConSenal(() => { }), new AlmacenamientoConFalloTransitorio());

        await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.ProcesarDocumentoAsync(Encargo(documento)));

        (await _dbContext.RevisionesIaDocumento.AnyAsync(r => r.DocumentoId == documento.Id)).Should().BeFalse();
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
    }

    /// <summary>D3: un Result fallido del proveedor de IA (sin API key, error de red, respuesta inválida...) también es un fallo real, no un éxito silencioso.</summary>
    [Fact]
    public async Task Lanza_si_el_proveedor_de_ia_falla()
    {
        var trabajador = CrearTrabajador();
        _dbContext.Trabajadores.Add(trabajador);
        var documento = Documento.DeTrabajador(trabajador.Id, _tipoApto.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, "archivo.pdf");
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var servicio = CrearServicio(new ExtraccionIaFalsa(
            Result.Fallo<MetadatosDocumentoExtraidosDto>(Error.Crear("DocumentAIRouter.SinProveedor", "No hay ningún proveedor de IA disponible."))));

        await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.ProcesarDocumentoAsync(Encargo(documento)));

        (await _dbContext.RevisionesIaDocumento.AnyAsync(r => r.DocumentoId == documento.Id)).Should().BeFalse();
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
    }

    /// <summary>
    /// Nivel 0 (DEC-33/REC-035) siempre abierto: lo que prueban estos tests
    /// es la lógica de verificación de Niveles 1-2, no el gate — que tiene
    /// su propia suite (ver InstruccionTratamientoIaGateTests).
    /// </summary>
    /// <summary>
    /// Lo que hace la estrategia de reintentos ante un commit ambiguo: la
    /// operación ya confirmó, pero se ejecuta otra vez entera.
    /// </summary>
    private sealed class TransaccionQueRepiteTrasConfirmar(Guid versionDocumento) : ITransaccionDocumentoBloqueado
    {
        public async Task<T> EjecutarAsync<T>(
            Guid documentoId, Func<Guid?, CancellationToken, Task<T>> operacion, CancellationToken cancellationToken = default)
        {
            await operacion(versionDocumento, cancellationToken);
            return await operacion(versionDocumento, cancellationToken);
        }
    }

    private sealed class InstruccionTratamientoIaSiempreHabilitada : IInstruccionTratamientoIaService
    {
        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class ExtraccionIaFalsa(Result<MetadatosDocumentoExtraidosDto> resultado) : IExtraccionMetadatosDocumentoIaService
    {
        public Task<Result<MetadatosDocumentoExtraidosDto>> ExtraerAsync(byte[] contenidoPdf, string nombreTipoDocumento, Guid? documentoId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(resultado);
    }

    private sealed class ExtraccionIaFalsaConSenal(Action alLlamar) : IExtraccionMetadatosDocumentoIaService
    {
        public Task<Result<MetadatosDocumentoExtraidosDto>> ExtraerAsync(byte[] contenidoPdf, string nombreTipoDocumento, Guid? documentoId = null, CancellationToken cancellationToken = default)
        {
            alLlamar();
            return Task.FromResult(Result.Fallo<MetadatosDocumentoExtraidosDto>(Error.Crear("Test.NoLlamar", "No debería llamarse.")));
        }
    }

    private sealed class AlmacenamientoFalso : IFileStorageService
    {
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            Task.FromResult("falso.pdf");

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream([1, 2, 3]));
    }

    /// <summary>Mismo comportamiento que DiskFileStorageService.AbrirAsync cuando el archivo no existe — ver ARQUITECTURA-IA-DOCUMENTAL, contrato de IFileStorageService.</summary>
    private sealed class AlmacenamientoQueFalla : IFileStorageService
    {
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            Task.FromResult("falso.pdf");

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new FileNotFoundException("No encontramos el archivo solicitado.", identificador);
    }

    private sealed class AlmacenamientoConFalloTransitorio : IFileStorageService
    {
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            Task.FromResult("falso.pdf");

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new IOException("El backend de almacenamiento no respondió.");
    }
}

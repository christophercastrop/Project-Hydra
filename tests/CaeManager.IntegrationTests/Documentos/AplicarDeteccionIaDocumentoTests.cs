using CaeManager.Domain.Common;
using CaeManager.Application.Documentos.Commands.AplicarDeteccionIaDocumento;
using CaeManager.Application.Documentos.Commands.CorregirRevisionIaDocumento;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Documentos;

/// <summary>
/// Fase D ("Aceptar lo detectado por la IA"): a diferencia de
/// ResolverRevisionIaDocumentoCommand (nunca toca el Documento, ver
/// RevisionIaDocumentoTests), este Command sí lo renueva con la fecha de
/// emisión que detectó la IA.
/// </summary>
public class AplicarDeteccionIaDocumentoTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _usuarioId = Guid.NewGuid();
    private CaeManagerDbContext _dbContext = null!;
    private Trabajador _trabajador = null!;
    private TipoDocumento _tipoConVencimientoAutomatico = null!;
    private TipoDocumento _tipoConVencimientoManual = null!;

    // Instante único del test: la siembra y las superficies que se miden leen el mismo día de negocio aunque la ejecución cruce
    // la medianoche de Europe/Madrid (RelojDePrueba, issue #2073). Se fija dentro del cuerpo de cada test, no solo en InitializeAsync.
    private readonly DateTimeOffset _instante = DateTimeOffset.UtcNow;

    public async Task InitializeAsync()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        _dbContext = new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
        await _dbContext.Database.MigrateAsync();

        var empresa = new Empresa("Detección IA S.L.");
        _dbContext.Empresas.Add(empresa);

        _trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "García", "77189989B");
        _dbContext.Trabajadores.Add(_trabajador);

        _tipoConVencimientoAutomatico = new TipoDocumento("Apto médico", 12, true, 1, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
        _tipoConVencimientoManual = new TipoDocumento("Formación PRL", null, false, 2, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
        _dbContext.TiposDocumento.AddRange(_tipoConVencimientoAutomatico, _tipoConVencimientoManual);
        await _dbContext.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _dbContext.Database.EnsureDeletedAsync();
        await _dbContext.DisposeAsync();
    }

    private AplicarDeteccionIaDocumentoCommandHandler CrearHandler(IReadOnlyList<Guid>? trabajadorIds = null) =>
        new(new RevisionIaDocumentoRepository(_dbContext), new DocumentoRepository(_dbContext), new AprobacionDocumentoRepository(_dbContext),
            new AuditoriaExtraccionIaRepository(_dbContext),
            _dbContext, new AlcanceDatosServiceFalso(trabajadorIds: trabajadorIds ?? [_trabajador.Id]),
            new CurrentUserServiceFalso(usuarioId: _usuarioId), new AlmacenamientoConPdfMinimoFalso(), new PublisherFalso(), _dbContext);

    /// <summary>
    /// La clave de archivo de los Documentos sembrados: el almacén falso abre cualquiera, porque la aceptación exige que el
    /// archivo se pueda abrir (sin archivo visible no hay «Aceptar»; esa regla la prueban los tests unitarios).
    /// </summary>
    private const string ArchivoDePrueba = "lectura-ia.pdf";

    private CorregirRevisionIaDocumentoCommandHandler CrearHandlerCorreccion(IReadOnlyList<Guid>? trabajadorIds = null) =>
        new(new RevisionIaDocumentoRepository(_dbContext), new DocumentoRepository(_dbContext), new AprobacionDocumentoRepository(_dbContext),
            new AuditoriaExtraccionIaRepository(_dbContext), _dbContext,
            new AlcanceDatosServiceFalso(trabajadorIds: trabajadorIds ?? [_trabajador.Id]),
            new CurrentUserServiceFalso(usuarioId: _usuarioId), new PublisherFalso(), _dbContext);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_aceptacion_individual_exige_la_lectura_mostrada_si_se_envia(bool cambiaFecha)
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var hoy = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(_trabajador.Id, _tipoConVencimientoAutomatico.Id,
            hoy.AddYears(-1), VigenciaDocumento.NoCaduca, ArchivoDePrueba);
        var revision = RevisionIaDocumento.Crear(documento.Id, 92, "Certificado", hoy, null, true, MotivosRevisionIa.TitularCotejado);
        _dbContext.Documentos.Add(documento);
        _dbContext.RevisionesIaDocumento.Add(revision);
        await _dbContext.SaveChangesAsync();
        var mostrada = new VersionLecturaIa(revision.Motivo, revision.FechaEmisionDetectada);
        revision.ActualizarLecturaOficial(cambiaFecha ? "Sin incidencias" : MotivosRevisionIa.CertificadoEnNegativo,
            cambiaFecha ? hoy.AddDays(-1) : hoy);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var handler = CrearHandler();
        var rechazo = await handler.Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id, VersionMostrada: mostrada), CancellationToken.None);
        rechazo.Error.Codigo.Should().Be("RevisionIa.LecturaModificada");
        (await _dbContext.RevisionesIaDocumento.AsNoTracking().SingleAsync(r => r.Id == revision.Id)).Resuelta.Should().BeFalse();
        (await _dbContext.Documentos.AsNoTracking().SingleAsync(d => d.Id == documento.Id)).FechaEmision.Should().Be(hoy.AddYears(-1));
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();

        var actual = new VersionLecturaIa(revision.Motivo, revision.FechaEmisionDetectada);
        var aceptacion = await handler.Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id, VersionMostrada: actual), CancellationToken.None);
        aceptacion.EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task La_aceptacion_no_confirma_si_cambia_la_lectura_entre_consulta_y_guardado(bool enBloque, bool soloFecha)
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var hoy = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(_trabajador.Id, _tipoConVencimientoAutomatico.Id,
            hoy.AddYears(-1), VigenciaDocumento.NoCaduca, ArchivoDePrueba);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();
        var revision = RevisionIaDocumento.Crear(documento.Id, 92, "Certificado", hoy, hoy.AddMonths(6),
            true, MotivosRevisionIa.TitularCotejado);
        _dbContext.RevisionesIaDocumento.Add(revision);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(_cadenaConexion)
            .AddInterceptors(new TenantSelladoInterceptor(tenant)).Options;
        await using var reproceso = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
        await using var tx = await reproceso.Database.BeginTransactionAsync();
        var pendiente = await reproceso.RevisionesIaDocumento.SingleAsync(r => r.Id == revision.Id);
        if (soloFecha)
            pendiente.ActualizarLecturaOficial("Sin incidencias", hoy.AddDays(-1));
        else
            pendiente.IncorporarAlertaOficial(MotivosRevisionIa.CertificadoEnNegativo);
        await reproceso.SaveChangesAsync();

        var aceptacion = CrearHandler().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id, enBloque, enBloque), CancellationToken.None);
        await using var observador = new NpgsqlConnection(_cadenaConexion);
        await observador.OpenAsync();
        await using var espera = new NpgsqlCommand(
            "SELECT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database() AND @pid = ANY(pg_blocking_pids(pid)))",
            observador);
        espera.Parameters.AddWithValue("pid", ((NpgsqlConnection)reproceso.Database.GetDbConnection()).ProcessID);
        using var plazo = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!(bool)(await espera.ExecuteScalarAsync(plazo.Token))!)
        {
            aceptacion.IsCompleted.Should().BeFalse("la revisión queda bloqueada por el reproceso");
            await Task.Delay(25, plazo.Token);
        }
        await tx.CommitAsync();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => aceptacion);
        _dbContext.ChangeTracker.Clear();
        var final = await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == revision.Id);
        final.TieneAlertaDeterminista.Should().Be(!soloFecha);
        final.FechaEmisionDetectada.Should().Be(soloFecha ? hoy.AddDays(-1) : hoy);
        final.Resuelta.Should().BeFalse();
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
        (await _dbContext.Documentos.SingleAsync(d => d.Id == documento.Id)).FechaEmision.Should().Be(hoy.AddYears(-1));
    }

    [Fact]
    public async Task El_lote_no_acepta_una_revision_si_el_reproceso_incorpora_una_alerta_mientras_espera()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var hoy = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(_trabajador.Id, _tipoConVencimientoAutomatico.Id,
            hoy.AddYears(-1), VigenciaDocumento.NoCaduca, ArchivoDePrueba);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();
        var revision = RevisionIaDocumento.Crear(documento.Id, 92, "Certificado", hoy, hoy.AddMonths(6),
            true, MotivosRevisionIa.TitularCotejado);
        _dbContext.RevisionesIaDocumento.Add(revision);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(_cadenaConexion)
            .AddInterceptors(new TenantSelladoInterceptor(tenant)).Options;
        await using var reproceso = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
        await using var tx = await reproceso.Database.BeginTransactionAsync();
        var pendiente = await reproceso.RevisionesIaDocumento.SingleAsync(r => r.Id == revision.Id);
        pendiente.IncorporarAlertaOficial(MotivosRevisionIa.CertificadoEnNegativo);
        await reproceso.SaveChangesAsync();

        var lote = CrearHandler().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id, true, true), CancellationToken.None);
        await using var observador = new NpgsqlConnection(_cadenaConexion);
        await observador.OpenAsync();
        await using var espera = new NpgsqlCommand(
            "SELECT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database() AND @pid = ANY(pg_blocking_pids(pid)))",
            observador);
        espera.Parameters.AddWithValue("pid", ((NpgsqlConnection)reproceso.Database.GetDbConnection()).ProcessID);
        using var plazo = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!(bool)(await espera.ExecuteScalarAsync(plazo.Token))!)
        {
            lote.IsCompleted.Should().BeFalse("la revisión queda bloqueada por el reproceso");
            await Task.Delay(25, plazo.Token);
        }
        await tx.CommitAsync();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => lote);
        _dbContext.ChangeTracker.Clear();
        var final = await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == revision.Id);
        final.TieneAlertaDeterminista.Should().BeTrue();
        final.Resuelta.Should().BeFalse();
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == documento.Id)).Should().BeFalse();
        (await _dbContext.Documentos.SingleAsync(d => d.Id == documento.Id)).FechaEmision.Should().Be(hoy.AddYears(-1));
    }

    [Fact]
    public async Task Renueva_el_documento_con_la_fecha_detectada_y_recalcula_el_vencimiento_automatico()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var fechaOriginal = DiaDeNegocio.Hoy().AddYears(-1);
        var documento = Documento.DeTrabajador(_trabajador.Id, _tipoConVencimientoAutomatico.Id, fechaOriginal, VigenciaDocumento.NoCaduca, ArchivoDePrueba);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var fechaDetectada = DiaDeNegocio.Hoy();
        var revision = RevisionIaDocumento.Crear(
            documento.Id, 92, "Apto médico", fechaDetectada, fechaDetectada.AddMonths(6), true, "Confianza baja");
        _dbContext.RevisionesIaDocumento.Add(revision);
        await _dbContext.SaveChangesAsync();

        var resultado = await CrearHandler().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var documentoActualizado = await _dbContext.Documentos.SingleAsync(d => d.Id == documento.Id);
        documentoActualizado.FechaEmision.Should().Be(fechaDetectada);
        // El tipo calcula vigencia automática (12 meses) — el vencimiento
        // real ignora el que detectó la IA (6 meses), igual que RenovarDocumentoCommand.
        documentoActualizado.FechaVencimiento.Should().Be(fechaDetectada.AddMonths(12));

        (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == revision.Id)).Resuelta.Should().BeTrue();
        var aprobacion = await _dbContext.AprobacionesDocumento.SingleAsync(a => a.DocumentoId == documento.Id);
        aprobacion.UsuarioId.Should().Be(_usuarioId);
    }

    /// <summary>Un documento ya sustituido (historial) con una revisión de IA pendiente, y su sustituto en uso.</summary>
    private async Task<(Documento Historial, RevisionIaDocumento Revision)> SembrarHistorialConRevisionPendienteAsync()
    {
        var fechaOriginal = DiaDeNegocio.Hoy().AddYears(-1);
        var historial = Documento.DeTrabajador(_trabajador.Id, _tipoConVencimientoAutomatico.Id, fechaOriginal, VigenciaDocumento.NoCaduca, ArchivoDePrueba);
        var vigente = historial.NuevoDelMismoTitular(DiaDeNegocio.Hoy().AddDays(-3), VigenciaDocumento.NoCaduca, null, null, AutorVersionDocumento.Desconocido);
        _dbContext.Documentos.AddRange(historial, vigente);
        historial.SustituirPor(vigente, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

        var fechaDetectada = DiaDeNegocio.Hoy();
        var revision = RevisionIaDocumento.Crear(
            historial.Id, 92, "Apto médico", fechaDetectada, fechaDetectada.AddMonths(6), true, "Confianza baja");
        _dbContext.RevisionesIaDocumento.Add(revision);
        await _dbContext.SaveChangesAsync();
        return (historial, revision);
    }

    [Fact]
    public async Task Aplicar_la_deteccion_sobre_un_documento_del_historial_se_rechaza_y_no_lo_toca()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var (historial, revision) = await SembrarHistorialConRevisionPendienteAsync();
        var emisionOriginal = historial.FechaEmision;

        var resultado = await CrearHandler().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.EnHistorial");
        _dbContext.ChangeTracker.Clear();
        (await _dbContext.Documentos.SingleAsync(d => d.Id == historial.Id)).FechaEmision.Should().Be(emisionOriginal);
        (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == revision.Id)).Resuelta.Should().BeFalse();
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == historial.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Corregir_la_lectura_sobre_un_documento_del_historial_se_rechaza_y_no_lo_toca()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var (historial, revision) = await SembrarHistorialConRevisionPendienteAsync();
        var emisionOriginal = historial.FechaEmision;

        var resultado = await CrearHandlerCorreccion().Handle(
            new CorregirRevisionIaDocumentoCommand(revision.Id, DiaDeNegocio.Hoy().AddDays(-10)), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.EnHistorial");
        _dbContext.ChangeTracker.Clear();
        (await _dbContext.Documentos.SingleAsync(d => d.Id == historial.Id)).FechaEmision.Should().Be(emisionOriginal);
        (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == revision.Id)).Resuelta.Should().BeFalse();
    }

    [Fact]
    public async Task Marca_como_confirmada_manual_la_auditoria_de_ia_ligada_al_documento()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var fechaOriginal = DiaDeNegocio.Hoy().AddYears(-1);
        var documento = Documento.DeTrabajador(_trabajador.Id, _tipoConVencimientoAutomatico.Id, fechaOriginal, VigenciaDocumento.NoCaduca, ArchivoDePrueba);
        _dbContext.Documentos.Add(documento);

        var fechaDetectada = DiaDeNegocio.Hoy();
        var auditoria = AuditoriaExtraccionIa.Crear(
            new string('a', AuditoriaExtraccionIa.LongitudHash), "Apto médico", "anthropic", 900,
            null, 0.01m, 1, 92, null, documento.Id);
        _dbContext.AuditoriasExtraccionIa.Add(auditoria);

        var revision = RevisionIaDocumento.Crear(
            documento.Id, 92, "Apto médico", fechaDetectada, fechaDetectada.AddMonths(6), true, "Confianza baja");
        revision.VincularAuditoriaExtraccionIa(auditoria.Id);
        _dbContext.RevisionesIaDocumento.Add(revision);
        await _dbContext.SaveChangesAsync();

        var resultado = await CrearHandler().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var auditoriaActualizada = await _dbContext.AuditoriasExtraccionIa.SingleAsync(a => a.Id == auditoria.Id);
        auditoriaActualizada.DecisionHumana.Should().Be(DecisionHumanaIa.ConfirmadaManual);
        auditoriaActualizada.UsuarioDecisionId.Should().Be(_usuarioId);
    }

    [Fact]
    public async Task Usa_la_fecha_de_vencimiento_detectada_cuando_el_tipo_no_calcula_vigencia_automatica()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var documento = Documento.DeTrabajador(_trabajador.Id, _tipoConVencimientoManual.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, ArchivoDePrueba);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var fechaDetectada = DiaDeNegocio.Hoy();
        var vencimientoDetectado = fechaDetectada.AddYears(3);
        var revision = RevisionIaDocumento.Crear(
            documento.Id, 90, "Formación PRL", fechaDetectada, vencimientoDetectado, true, "Confianza baja");
        _dbContext.RevisionesIaDocumento.Add(revision);
        await _dbContext.SaveChangesAsync();

        var resultado = await CrearHandler().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (await _dbContext.Documentos.SingleAsync(d => d.Id == documento.Id)).FechaVencimiento.Should().Be(vencimientoDetectado);
    }

    [Fact]
    public async Task Falla_si_la_ia_no_detecto_fecha_de_emision()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var documento = Documento.DeTrabajador(_trabajador.Id, _tipoConVencimientoAutomatico.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, ArchivoDePrueba);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var revision = RevisionIaDocumento.Crear(documento.Id, 40, null, null, null, null, "Confianza muy baja");
        _dbContext.RevisionesIaDocumento.Add(revision);
        await _dbContext.SaveChangesAsync();

        var resultado = await CrearHandler().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("RevisionIa.SinFechaDetectada");
    }

    [Fact]
    public async Task Falla_si_la_revision_ya_estaba_resuelta()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var documento = Documento.DeTrabajador(_trabajador.Id, _tipoConVencimientoAutomatico.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, ArchivoDePrueba);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var revision = RevisionIaDocumento.Crear(
            documento.Id, 92, "Apto médico", DiaDeNegocio.Hoy(), null, true, "Confianza baja");
        revision.Resolver();
        _dbContext.RevisionesIaDocumento.Add(revision);
        await _dbContext.SaveChangesAsync();

        var resultado = await CrearHandler().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("RevisionIa.YaResuelta");
    }

    [Fact]
    public async Task Falla_como_no_encontrada_cuando_el_trabajador_no_es_visible()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var documento = Documento.DeTrabajador(_trabajador.Id, _tipoConVencimientoAutomatico.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, ArchivoDePrueba);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();

        var revision = RevisionIaDocumento.Crear(
            documento.Id, 92, "Apto médico", DiaDeNegocio.Hoy(), null, true, "Confianza baja");
        _dbContext.RevisionesIaDocumento.Add(revision);
        await _dbContext.SaveChangesAsync();

        var resultado = await CrearHandler(trabajadorIds: [Guid.NewGuid()])
            .Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("RevisionIa.NoEncontrada");
    }

    [Fact]
    public async Task Corregir_a_mano_falla_como_no_encontrada_fuera_del_alcance_y_no_persiste_mutaciones()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var fechaOriginal = DiaDeNegocio.Hoy().AddYears(-1);
        var documento = Documento.DeTrabajador(_trabajador.Id, _tipoConVencimientoAutomatico.Id, fechaOriginal, VigenciaDocumento.NoCaduca, ArchivoDePrueba);
        _dbContext.Documentos.Add(documento);
        var revision = RevisionIaDocumento.Crear(documento.Id, 92, "Apto médico", fechaOriginal, null, true, "Confianza baja");
        _dbContext.RevisionesIaDocumento.Add(revision);
        await _dbContext.SaveChangesAsync();

        var resultado = await CrearHandlerCorreccion(trabajadorIds: [Guid.NewGuid()])
            .Handle(new CorregirRevisionIaDocumentoCommand(revision.Id, DiaDeNegocio.Hoy()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("RevisionIa.NoEncontrada");
        (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == revision.Id)).Resuelta.Should().BeFalse();
        (await _dbContext.Documentos.SingleAsync(d => d.Id == documento.Id)).FechaEmision.Should().Be(fechaOriginal);
        (await _dbContext.AprobacionesDocumento.CountAsync(a => a.DocumentoId == documento.Id)).Should().Be(0);
    }
}

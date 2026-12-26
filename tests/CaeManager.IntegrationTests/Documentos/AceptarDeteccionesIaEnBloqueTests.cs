using CaeManager.Application.Asignaciones;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.AceptarDeteccionesIaEnBloque;
using CaeManager.Application.Documentos.Commands.AplicarDeteccionIaDocumento;
using CaeManager.Application.Documentos.Queries.ObtenerRevisionesIaPendientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Documentos;

/// <summary>
/// Aceptar en bloque la Revisión IA: contra base real, cada elemento es la aceptación individual de siempre
/// (misma autorización, mismo alcance, una aprobación y una decisión de auditoría por Documento a nombre del usuario
/// actual) y uno que falla —fuera de alcance, en historial, o de un tipo cuya vigencia confirma el Gestor CAE a
/// mano— no toca su Documento ni tumba a los demás.
/// </summary>
public class AceptarDeteccionesIaEnBloqueTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _usuarioId = Guid.NewGuid();
    private CaeManagerDbContext _dbContext = null!;
    private Trabajador _visible = null!;
    private Trabajador _ajeno = null!;
    private TipoDocumento _tipoAutomatico = null!;
    private TipoDocumento _tipoManual = null!;
    private Empresa _empresa = null!;
    private TipoDocumento _tipoEmpresaAutomatico = null!;
    private int _contadorAuditorias;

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

        _empresa = new Empresa("Bloque IA S.L.");
        _dbContext.Empresas.Add(_empresa);
        _visible = Trabajador.DeEmpresa(_empresa.Id, "Ana", "García", "77189989B");
        _ajeno = Trabajador.DeEmpresa(_empresa.Id, "Luis", "Pérez", "12345678Z");
        _dbContext.Trabajadores.AddRange(_visible, _ajeno);

        _tipoAutomatico = new TipoDocumento("Apto médico", 12, true, 1, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
        _tipoManual = new TipoDocumento("Formación PRL", null, false, 2, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
        _tipoEmpresaAutomatico = new TipoDocumento("Seguro de responsabilidad civil", 12, true, 3, AmbitoAplicacion.Empresa, requerido: RequisitoDocumental.Si);
        _dbContext.TiposDocumento.AddRange(_tipoAutomatico, _tipoManual, _tipoEmpresaAutomatico);
        await _dbContext.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _dbContext.Database.EnsureDeletedAsync();
        await _dbContext.DisposeAsync();
    }

    /// <summary>Despacha al handler real de la aceptación individual: lo que se prueba es la composición, no un doble.</summary>
    private sealed class MediadorDirecto(AplicarDeteccionIaDocumentoCommandHandler individual) : IMediator
    {
        public async Task<T> Send<T>(IRequest<T> request, CancellationToken cancellationToken = default) =>
            request is AplicarDeteccionIaDocumentoCommand c
                ? (T)(object)await individual.Handle(c, cancellationToken)
                : throw new NotSupportedException(request.GetType().Name);

        public Task Send<T>(T request, CancellationToken cancellationToken = default) where T : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<T> CreateStream<T>(IStreamRequest<T> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<T>(T notification, CancellationToken cancellationToken = default) where T : INotification => throw new NotSupportedException();
    }

    private sealed class DescarteDeContexto(CaeManagerDbContext db) : IDescarteCambiosPendientes
    {
        public void DescartarCambiosPendientes() => db.ChangeTracker.Clear();
    }

    private AceptarDeteccionesIaEnBloqueCommandHandler CrearBloque(IReadOnlyList<Guid>? trabajadorIds = null) => new(
        new MediadorDirecto(new AplicarDeteccionIaDocumentoCommandHandler(
            new RevisionIaDocumentoRepository(_dbContext), new DocumentoRepository(_dbContext), new AprobacionDocumentoRepository(_dbContext),
            new AuditoriaExtraccionIaRepository(_dbContext), _dbContext, new AlcanceDatosServiceFalso(trabajadorIds: trabajadorIds),
            new CurrentUserServiceFalso(usuarioId: _usuarioId), new AlmacenamientoConPdfMinimoFalso(), new PublisherFalso(), _dbContext)),
        new DescarteDeContexto(_dbContext), NullLogger<AceptarDeteccionesIaEnBloqueCommandHandler>.Instance);

    /// <summary>
    /// La clave de archivo de los Documentos sembrados: el almacén falso abre cualquiera, porque la aceptación exige que el
    /// archivo se pueda abrir (sin archivo visible no hay «Aceptar»; esa regla la prueban los tests unitarios).
    /// </summary>
    private const string ArchivoDePrueba = "lectura-ia.pdf";

    private Task<(Documento Documento, RevisionIaDocumento Revision, AuditoriaExtraccionIa Auditoria)> SembrarAsync(
        Trabajador titular, TipoDocumento tipo, string motivo = "Confianza baja") =>
        SembrarAsync(Documento.DeTrabajador(titular.Id, tipo.Id, DiaDeNegocio.Hoy().AddYears(-1), VigenciaDocumento.NoCaduca, ArchivoDePrueba), tipo, motivo);

    /// <summary>
    /// Un Documento de Empresa: un Documento de Trabajador solo entra en bloque si su motivo lleva la marca de titular
    /// cotejado (<see cref="MotivosRevisionIa.TitularCotejado"/>), así que lo que debe aceptarse en bloque sin ella se
    /// siembra de Empresa.
    /// </summary>
    private Task<(Documento Documento, RevisionIaDocumento Revision, AuditoriaExtraccionIa Auditoria)> SembrarDeEmpresaAsync(
        TipoDocumento tipo, string motivo = "Confianza baja") =>
        SembrarAsync(Documento.DeEmpresa(_empresa.Id, tipo.Id, DiaDeNegocio.Hoy().AddYears(-1), VigenciaDocumento.NoCaduca, ArchivoDePrueba), tipo, motivo);

    private async Task<(Documento Documento, RevisionIaDocumento Revision, AuditoriaExtraccionIa Auditoria)> SembrarAsync(
        Documento documento, TipoDocumento tipo, string motivo, DateOnly? vencimientoLeido = null)
    {
        _dbContext.Documentos.Add(documento);
        var auditoria = AuditoriaExtraccionIa.Crear(
            new string((char)('a' + _contadorAuditorias++), AuditoriaExtraccionIa.LongitudHash), tipo.Nombre, "anthropic", 900,
            null, 0.01m, 1, 92, null, documento.Id);
        _dbContext.AuditoriasExtraccionIa.Add(auditoria);
        var detectada = DiaDeNegocio.Hoy();
        var revision = RevisionIaDocumento.Crear(documento.Id, 92, tipo.Nombre, detectada, vencimientoLeido ?? detectada.AddYears(3), true, motivo);
        revision.VincularAuditoriaExtraccionIa(auditoria.Id);
        _dbContext.RevisionesIaDocumento.Add(revision);
        await _dbContext.SaveChangesAsync();
        return (documento, revision, auditoria);
    }

    [Fact]
    public async Task Un_elemento_que_no_se_puede_aceptar_falla_sin_tocar_su_documento_ni_tumbar_los_demas()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var buena1 = await SembrarAsync(_visible, _tipoAutomatico, MotivosRevisionIa.TitularCotejado);
        var fueraDeAlcance = await SembrarAsync(_ajeno, _tipoAutomatico, MotivosRevisionIa.TitularCotejado);
        var vigenciaAMano = await SembrarAsync(_visible, _tipoManual, MotivosRevisionIa.TitularCotejado);
        var buena2 = await SembrarAsync(_visible, _tipoAutomatico, MotivosRevisionIa.TitularCotejado);
        var emisionFuera = fueraDeAlcance.Documento.FechaEmision;
        var emisionAMano = vigenciaAMano.Documento.FechaEmision;
        var vencimientoAMano = vigenciaAMano.Documento.FechaVencimiento;

        var resultado = await CrearBloque([_visible.Id]).Handle(new AceptarDeteccionesIaEnBloqueCommand(
            [buena1.Revision.Id, fueraDeAlcance.Revision.Id, vigenciaAMano.Revision.Id, buena2.Revision.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Aceptadas.Should().Be(2, "control positivo: las dos revisiones válidas se aceptaron, también la que va tras los fallos");
        resultado.Valor.Resultados.Single(r => r.RevisionId == fueraDeAlcance.Revision.Id).CodigoError.Should().Be("RevisionIa.NoEncontrada");
        resultado.Valor.Resultados.Single(r => r.RevisionId == vigenciaAMano.Revision.Id).CodigoError
            .Should().Be(CodigosRevisionIa.CodigoVigenciaARevisarIndividualmente);

        _dbContext.ChangeTracker.Clear();
        foreach (var aceptada in new[] { buena1, buena2 })
        {
            (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == aceptada.Revision.Id)).Resuelta.Should().BeTrue();
            (await _dbContext.Documentos.SingleAsync(d => d.Id == aceptada.Documento.Id)).FechaVencimiento
                .Should().Be(DiaDeNegocio.Hoy().AddMonths(12), "la IA leyó una fecha posterior y la calculada por el tipo es el máximo");
            var aprobacion = await _dbContext.AprobacionesDocumento.SingleAsync(a => a.DocumentoId == aceptada.Documento.Id);
            aprobacion.UsuarioId.Should().Be(_usuarioId);
            var auditoria = await _dbContext.AuditoriasExtraccionIa.SingleAsync(a => a.Id == aceptada.Auditoria.Id);
            auditoria.DecisionHumana.Should().Be(DecisionHumanaIa.ConfirmadaManual);
            auditoria.UsuarioDecisionId.Should().Be(_usuarioId, "una decisión por Documento, a nombre del usuario actual");
        }

        foreach (var intacta in new[] { fueraDeAlcance, vigenciaAMano })
        {
            (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == intacta.Revision.Id)).Resuelta.Should().BeFalse();
            (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == intacta.Documento.Id)).Should().BeFalse();
            (await _dbContext.AuditoriasExtraccionIa.SingleAsync(a => a.Id == intacta.Auditoria.Id)).DecisionHumana.Should().BeNull();
        }

        (await _dbContext.Documentos.SingleAsync(d => d.Id == fueraDeAlcance.Documento.Id)).FechaEmision.Should().Be(emisionFuera);
        var aMano = await _dbContext.Documentos.SingleAsync(d => d.Id == vigenciaAMano.Documento.Id);
        aMano.FechaEmision.Should().Be(emisionAMano, "la vigencia que confirma el Gestor CAE a mano no se pisa en bloque");
        aMano.FechaVencimiento.Should().Be(vencimientoAMano);
    }

    [Fact]
    public async Task Una_revision_con_alerta_o_lectura_parcial_persistida_falla_en_el_bloque_y_no_se_toca()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var buena = await SembrarDeEmpresaAsync(_tipoEmpresaAutomatico);
        var noApto = await SembrarDeEmpresaAsync(_tipoEmpresaAutomatico, $"Confianza baja; {MotivosRevisionIa.NoAptoORestriccion}");
        var parcial = await SembrarDeEmpresaAsync(_tipoEmpresaAutomatico, MotivosRevisionIa.LecturaParcial(26));
        var emision = noApto.Documento.FechaEmision;

        var resultado = await CrearBloque().Handle(new AceptarDeteccionesIaEnBloqueCommand(
            [noApto.Revision.Id, parcial.Revision.Id, buena.Revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(1, "control positivo: la revisión sin alerta se acepta tras los dos fallos");
        resultado.Valor.Resultados.Where(r => !r.Aceptada).Should().HaveCount(2)
            .And.OnlyContain(r => r.CodigoError == CodigosRevisionIa.CodigoAlertaARevisarIndividualmente);

        _dbContext.ChangeTracker.Clear();
        foreach (var intacta in new[] { noApto, parcial })
        {
            (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == intacta.Revision.Id)).Resuelta.Should().BeFalse();
            (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == intacta.Documento.Id)).Should().BeFalse();
            (await _dbContext.AuditoriasExtraccionIa.SingleAsync(a => a.Id == intacta.Auditoria.Id)).DecisionHumana.Should().BeNull();
            (await _dbContext.Documentos.SingleAsync(d => d.Id == intacta.Documento.Id)).FechaEmision.Should().Be(emision);
        }
    }

    [Fact]
    public async Task Un_documento_de_trabajador_falla_en_el_bloque_aunque_no_tenga_alerta_y_no_se_toca()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var deTrabajador = await SembrarAsync(_visible, _tipoAutomatico);
        var deEmpresa = await SembrarDeEmpresaAsync(_tipoEmpresaAutomatico);
        var emision = deTrabajador.Documento.FechaEmision;

        var resultado = await CrearBloque().Handle(new AceptarDeteccionesIaEnBloqueCommand(
            [deTrabajador.Revision.Id, deEmpresa.Revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(1, "control positivo: el de Empresa se acepta tras el que falla");
        resultado.Valor.Resultados.Single(r => r.RevisionId == deTrabajador.Revision.Id).CodigoError
            .Should().Be(CodigosRevisionIa.CodigoTitularSinCotejarARevisarIndividualmente);

        _dbContext.ChangeTracker.Clear();
        (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == deTrabajador.Revision.Id)).Resuelta.Should().BeFalse();
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == deTrabajador.Documento.Id)).Should().BeFalse();
        (await _dbContext.AuditoriasExtraccionIa.SingleAsync(a => a.Id == deTrabajador.Auditoria.Id)).DecisionHumana.Should().BeNull();
        (await _dbContext.Documentos.SingleAsync(d => d.Id == deTrabajador.Documento.Id)).FechaEmision.Should().Be(emision);
        (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == deEmpresa.Revision.Id)).Resuelta.Should().BeTrue();
    }

    /// <summary>
    /// Alerta de titular (decisión de Chris, 2026-12-06, paso 2; caso C1 del piloto): el A1 de otra persona, del tipo
    /// correcto, con fecha y firma, falla en el bloque y no se toca. El Documento de Trabajador cuyo nombre leído es el del
    /// Trabajador (marca de titular cotejado) vuelve a entrar en el bloque.
    /// </summary>
    [Fact]
    public async Task En_el_bloque_el_documento_de_otra_persona_falla_y_el_del_trabajador_cotejado_entra()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var deOtraPersona = await SembrarAsync(_visible, _tipoAutomatico, MotivosRevisionIa.TitularNoCoincide);
        var cotejado = await SembrarAsync(_visible, _tipoAutomatico, $"Propuesta lista para confirmación humana; {MotivosRevisionIa.TitularCotejado}");
        var emision = deOtraPersona.Documento.FechaEmision;

        var resultado = await CrearBloque().Handle(new AceptarDeteccionesIaEnBloqueCommand(
            [deOtraPersona.Revision.Id, cotejado.Revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(1, "control positivo: el Documento de Trabajador cotejado se acepta tras el que falla");
        resultado.Valor.Resultados.Single(r => r.RevisionId == deOtraPersona.Revision.Id).CodigoError
            .Should().Be(CodigosRevisionIa.CodigoAlertaARevisarIndividualmente);

        _dbContext.ChangeTracker.Clear();
        (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == deOtraPersona.Revision.Id)).Resuelta.Should().BeFalse();
        (await _dbContext.AprobacionesDocumento.AnyAsync(a => a.DocumentoId == deOtraPersona.Documento.Id)).Should().BeFalse();
        (await _dbContext.Documentos.SingleAsync(d => d.Id == deOtraPersona.Documento.Id)).FechaEmision.Should().Be(emision);
        (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == cotejado.Revision.Id)).Resuelta.Should().BeTrue();
    }

    [Fact]
    public async Task Un_documento_ya_sustituido_falla_en_el_bloque_y_no_se_toca()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var historial = Documento.DeEmpresa(_empresa.Id, _tipoEmpresaAutomatico.Id, DiaDeNegocio.Hoy().AddYears(-1), VigenciaDocumento.NoCaduca, ArchivoDePrueba);
        var vigente = historial.NuevoDelMismoTitular(DiaDeNegocio.Hoy().AddDays(-3), VigenciaDocumento.NoCaduca, null, null, AutorVersionDocumento.Desconocido);
        _dbContext.Documentos.AddRange(historial, vigente);
        historial.SustituirPor(vigente, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        var revision = RevisionIaDocumento.Crear(historial.Id, 96, _tipoEmpresaAutomatico.Nombre, DiaDeNegocio.Hoy(), null, true, "Confianza baja");
        _dbContext.RevisionesIaDocumento.Add(revision);
        await _dbContext.SaveChangesAsync();
        var emision = historial.FechaEmision;

        var resultado = await CrearBloque().Handle(new AceptarDeteccionesIaEnBloqueCommand([revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(0);
        resultado.Valor.Resultados.Single().CodigoError.Should().Be("Documento.EnHistorial");
        _dbContext.ChangeTracker.Clear();
        (await _dbContext.Documentos.SingleAsync(d => d.Id == historial.Id)).FechaEmision.Should().Be(emision);
        (await _dbContext.RevisionesIaDocumento.SingleAsync(r => r.Id == revision.Id)).Resuelta.Should().BeFalse();
    }

    [Fact]
    public async Task La_consulta_marca_VigenciaLaFijaElTipo_igual_que_la_propiedad_del_dominio()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var automatico = await SembrarAsync(_visible, _tipoAutomatico);
        var manual = await SembrarAsync(_visible, _tipoManual);
        var tipoManualConMeses = new TipoDocumento("Formación con vigencia orientativa", 12, false, 4, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
        _dbContext.TiposDocumento.Add(tipoManualConMeses);
        var manualConMeses = await SembrarAsync(_visible, tipoManualConMeses);
        var consulta = new ObtenerRevisionesIaPendientesQueryHandler(
            _dbContext, _dbContext, _dbContext, _dbContext,
            new ResolverClientePrincipalService(_dbContext, _dbContext, _dbContext), new AlcanceDatosServiceFalso(trabajadorIds: [_visible.Id]), _dbContext);

        var revisiones = await consulta.Handle(new ObtenerRevisionesIaPendientesQuery(), CancellationToken.None);

        revisiones.Should().HaveCount(3, "control positivo: la consulta devuelve las tres");
        foreach (var (revision, tipo) in new[]
            { (automatico.Revision, _tipoAutomatico), (manual.Revision, _tipoManual), (manualConMeses.Revision, tipoManualConMeses) })
            revisiones.Single(r => r.Id == revision.Id).VigenciaLaFijaElTipo.Should().Be(tipo.FijaVigenciaDesdeLaEmision, tipo.Nombre);
        revisiones.Single(r => r.Id == automatico.Revision.Id).VersionDocumento.Should().Be(automatico.Documento.Version, "es la que vuelve al aceptar o corregir");
        revisiones.Single(r => r.Id == automatico.Revision.Id).VigenciaLaFijaElTipo.Should().BeTrue();
        revisiones.Single(r => r.Id == manual.Revision.Id).VigenciaLaFijaElTipo.Should().BeFalse();
        revisiones.Single(r => r.Id == manualConMeses.Revision.Id).VigenciaLaFijaElTipo.Should().BeFalse();
    }

    /// <summary>Lo mismo con el vencimiento que ya consta en el Documento.</summary>
    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, false)] // consta otra fecha y limitaría la vigencia de la emisión leída: lo ve una persona
    [InlineData(400, true)] // posterior también a la calculada con la emisión leída: no cambia nada
    public async Task La_consulta_y_el_bloque_coinciden_segun_el_vencimiento_del_documento_frente_al_calculado(int dias, bool entraEnBloque)
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var emision = DiaDeNegocio.Hoy().AddYears(-1);
        var sembrado = await SembrarAsync(
            Documento.DeTrabajador(_visible.Id, _tipoAutomatico.Id, emision,
                VigenciaDocumento.VenceEl(emision.AddMonths(12).AddDays(dias)), ArchivoDePrueba),
            _tipoAutomatico, MotivosRevisionIa.TitularCotejado);
        var consulta = new ObtenerRevisionesIaPendientesQueryHandler(
            _dbContext, _dbContext, _dbContext, _dbContext,
            new ResolverClientePrincipalService(_dbContext, _dbContext, _dbContext), new AlcanceDatosServiceFalso(trabajadorIds: [_visible.Id]), _dbContext);

        var revisiones = await consulta.Handle(new ObtenerRevisionesIaPendientesQuery(), CancellationToken.None);
        var resultado = await CrearBloque([_visible.Id]).Handle(
            new AceptarDeteccionesIaEnBloqueCommand([sembrado.Revision.Id]), CancellationToken.None);

        revisiones.Single().VigenciaLaFijaElTipo.Should().Be(entraEnBloque);
        resultado.Valor.Aceptadas.Should().Be(entraEnBloque ? 1 : 0);
    }

    /// <summary>La pantalla ofrece en bloque lo mismo que el servidor acepta, también en el día límite.</summary>
    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task La_consulta_y_el_bloque_coinciden_segun_el_vencimiento_leido_frente_al_calculado(int dias, bool entraEnBloque)
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var hoy = DiaDeNegocio.Hoy();
        var emision = hoy.AddYears(-1);
        var sembrado = await SembrarAsync(
            Documento.DeTrabajador(_visible.Id, _tipoAutomatico.Id, emision, VigenciaDocumento.NoCaduca, ArchivoDePrueba),
            _tipoAutomatico, MotivosRevisionIa.TitularCotejado, hoy.AddMonths(12).AddDays(dias));
        var consulta = new ObtenerRevisionesIaPendientesQueryHandler(
            _dbContext, _dbContext, _dbContext, _dbContext,
            new ResolverClientePrincipalService(_dbContext, _dbContext, _dbContext), new AlcanceDatosServiceFalso(trabajadorIds: [_visible.Id]), _dbContext);

        var revisiones = await consulta.Handle(new ObtenerRevisionesIaPendientesQuery(), CancellationToken.None);
        var resultado = await CrearBloque([_visible.Id]).Handle(
            new AceptarDeteccionesIaEnBloqueCommand([sembrado.Revision.Id]), CancellationToken.None);

        revisiones.Single().VigenciaLaFijaElTipo.Should().Be(entraEnBloque);
        resultado.Valor.Aceptadas.Should().Be(entraEnBloque ? 1 : 0);
        _dbContext.ChangeTracker.Clear();
        var final = await _dbContext.Documentos.SingleAsync(d => d.Id == sembrado.Documento.Id);
        final.FechaEmision.Should().Be(entraEnBloque ? hoy : emision);
        if (!entraEnBloque)
            resultado.Valor.Resultados.Single().CodigoError.Should().Be(CodigosRevisionIa.CodigoVigenciaARevisarIndividualmente);
    }
}

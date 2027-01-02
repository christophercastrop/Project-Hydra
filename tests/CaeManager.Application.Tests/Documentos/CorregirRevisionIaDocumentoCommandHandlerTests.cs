using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.CorregirRevisionIaDocumento;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.DocumentosIa;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.DocumentosIa;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

public class CorregirRevisionIaDocumentoCommandHandlerTests
{
    [Fact]
    public async Task Corrige_la_fecha_y_resuelve_la_revision_en_el_mismo_guardado()
    {
        var documento = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2025, 1, 1), VigenciaDocumento.NoCaduca);
        var revision = RevisionIaDocumento.Crear(documento.Id, 65, null, null, null, null, "Confianza baja");
        var documentos = new DocumentoRepositorioFalso();
        documentos.Agregar(documento);
        var revisiones = new RevisionesFalsas(revision);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(new TipoDocumento("Formación", 12, true, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si));
        // El tipo del documento se fija al tipo de la consulta para comprobar el recálculo real.
        documento = Documento.DeTrabajador(documento.TrabajadorId!.Value, tipos.ListaTiposDocumento[0].Id, new DateOnly(2025, 1, 1), VigenciaDocumento.NoCaduca);
        documentos.Documentos[0] = documento;
        revision = RevisionIaDocumento.Crear(documento.Id, 65, null, null, null, null, "Confianza baja");
        var auditoria = AuditoriaExtraccionIa.Crear(new string('a', AuditoriaExtraccionIa.LongitudHash), "Formación", "prueba", 1, null, null, 2, 65, null, documento.Id);
        revision.VincularAuditoriaExtraccionIa(auditoria.Id);
        revisiones = new RevisionesFalsas(revision);
        var unitOfWork = new UnitOfWorkFalso();
        var aprobaciones = new AprobacionesFalsas();
        var auditorias = new AuditoriaExtraccionIaRepositorioFalso();
        auditorias.Agregar(auditoria);
        var acreditaciones = new AcreditacionDocumentoPlataformaRepositorioFalso();
        var propia = new AcreditacionDocumentoPlataforma(documento.Id, Guid.NewGuid());
        var otra = new AcreditacionDocumentoPlataforma(Guid.NewGuid(), Guid.NewGuid());
        propia.MarcarSubida();
        otra.MarcarSubida();
        acreditaciones.Acreditaciones.AddRange([propia, otra]);
        await using var proveedor = PublicacionRevisionIa.Crear(acreditaciones);

        var resultado = await CrearHandler(revisiones, documentos, tipos, unitOfWork, aprobaciones: aprobaciones,
            auditorias: auditorias, publisher: proveedor.GetRequiredService<IPublisher>()).Handle(
            new CorregirRevisionIaDocumentoCommand(revision.Id, new DateOnly(2026, 2, 10)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        documento.FechaEmision.Should().Be(new DateOnly(2026, 2, 10));
        documento.FechaVencimiento.Should().Be(new DateOnly(2027, 2, 10));
        propia.Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
        otra.Estado.Should().Be(EstadoAcreditacion.Subida);
        revision.Resuelta.Should().BeTrue();
        aprobaciones.Aprobaciones.Should().ContainSingle().Which.UsuarioId.Should().NotBeEmpty();
        auditoria.DecisionHumana.Should().Be(DecisionHumanaIa.DescartadaManual);
        auditoria.UsuarioDecisionId.Should().Be(aprobaciones.Aprobaciones.Single().UsuarioId);
        unitOfWork.VecesGuardado.Should().Be(1, "corregir y resolver se confirman juntos");
    }

    [Theory]
    [InlineData("2026-06-30", "2026-06-30")] // propio del documento, anterior al calculado: se mantiene
    [InlineData("2026-12-31", "2026-12-31")] // posterior a la calculada de entonces (el plazo se acortó), pero anterior a la nueva: es un límite
    [InlineData("2030-01-01", "2027-02-10")] // posterior: manda la calculada
    public async Task Corregir_la_emision_vence_en_la_fecha_que_llegue_antes(string guardado, string esperado)
    {
        var (documento, revision, resultado) = await CorregirConVencimientoGuardadoAsync(guardado);

        resultado.EsExitoso.Should().BeTrue();
        documento.FechaEmision.Should().Be(new DateOnly(2026, 2, 10));
        documento.FechaVencimiento.Should().Be(DateOnly.ParseExact(esperado, "yyyy-MM-dd"));
        revision.Resuelta.Should().BeTrue();
    }

    /// <summary>
    /// La fecha que se calculó con un plazo más largo no se distingue de una escrita: también limita, y si la emisión
    /// nueva la supera, se pide resolverlo en la ficha en vez de alargarla.
    /// </summary>
    [Fact]
    public async Task Corregir_la_emision_mas_alla_de_la_fecha_calculada_con_el_plazo_anterior_se_rechaza()
    {
        var (documento, revision, resultado) = await CorregirConVencimientoGuardadoAsync("2026-12-05", emision: new DateOnly(2026, 12, 10));

        resultado.Error.Codigo.Should().Be("Documento.VencimientoAnteriorALaEmision");
        documento.FechaEmision.Should().Be(new DateOnly(2025, 12, 1));
        revision.Resuelta.Should().BeFalse();
    }

    [Fact]
    public async Task Corregir_la_emision_a_un_dia_posterior_al_vencimiento_propio_se_rechaza_sin_resolver_la_revision()
    {
        var (documento, revision, resultado) = await CorregirConVencimientoGuardadoAsync("2026-01-31");

        resultado.Error.Codigo.Should().Be("Documento.VencimientoAnteriorALaEmision");
        documento.FechaEmision.Should().Be(new DateOnly(2025, 12, 1));
        revision.Resuelta.Should().BeFalse();
    }

    [Theory]
    [InlineData("2026-12-01", "2026-06-30", "2026-06-30")] // leído anterior al calculado: vale el leído
    [InlineData("2026-06-30", "2026-08-31", "2026-06-30")] // el propio llega antes que el leído
    [InlineData("2026-08-31", "2026-06-30", "2026-06-30")] // el leído llega antes que el propio
    [InlineData("2026-12-01", "2030-01-01", "2027-02-10")] // leído posterior: manda la calculada
    [InlineData("2026-12-01", "2026-02-09", "2027-02-10")] // leído anterior a la emisión confirmada: no cuenta
    public async Task Corregir_la_emision_tiene_en_cuenta_el_vencimiento_leido(string guardado, string leido, string esperado)
    {
        var (documento, _, resultado) = await CorregirConVencimientoGuardadoAsync(guardado, leido);

        resultado.EsExitoso.Should().BeTrue();
        documento.FechaVencimiento.Should().Be(DateOnly.ParseExact(esperado, "yyyy-MM-dd"));
    }

    [Fact]
    public async Task Corregir_con_una_emision_futura_se_rechaza_con_su_mensaje_sin_resolver_la_revision()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var (documento, revision, resultado) = await CorregirConVencimientoGuardadoAsync(
            "2026-12-01", emision: DiaDeNegocio.Hoy().AddDays(1));

        resultado.Error.Codigo.Should().Be("Documento.EmisionFutura");
        resultado.Error.Mensaje.Should().Be("La fecha de emisión no puede ser futura.");
        documento.FechaEmision.Should().Be(new DateOnly(2025, 12, 1));
        revision.Resuelta.Should().BeFalse();
    }

    [Fact]
    public async Task Corregir_con_la_emision_de_hoy_se_guarda()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var (documento, revision, resultado) = await CorregirConVencimientoGuardadoAsync(
            "2099-12-01", emision: DiaDeNegocio.Hoy());

        resultado.EsExitoso.Should().BeTrue();
        documento.FechaEmision.Should().Be(DiaDeNegocio.Hoy());
        revision.Resuelta.Should().BeTrue();
    }

    [Theory]
    [InlineData("2026-02-09", false)] // el vencimiento que se conserva es anterior a la emisión nueva
    [InlineData("2026-02-10", true)] // vence el mismo día de la emisión: es coherente
    public async Task Con_un_tipo_sin_vencimiento_automatico_la_emision_se_compara_con_el_vencimiento_que_se_conserva(
        string guardado, bool aceptada)
    {
        var (documento, revision, resultado) = await CorregirConVencimientoGuardadoAsync(guardado, vencimientoAutomatico: false);

        resultado.EsExitoso.Should().Be(aceptada);
        revision.Resuelta.Should().Be(aceptada);
        documento.FechaVencimiento.Should().Be(DateOnly.ParseExact(guardado, "yyyy-MM-dd"));
        documento.FechaEmision.Should().Be(aceptada ? new DateOnly(2026, 2, 10) : new DateOnly(2025, 12, 1));
        if (!aceptada)
            resultado.Error.Codigo.Should().Be("Documento.VencimientoAnteriorALaEmision");
    }

    private static async Task<(Documento Documento, RevisionIaDocumento Revision, Result Resultado)> CorregirConVencimientoGuardadoAsync(
        string guardado, string? leido = null, DateOnly? emision = null, bool vencimientoAutomatico = true)
    {
        var tipo = new TipoDocumento("Formación", vencimientoAutomatico ? 12 : null, vencimientoAutomatico, 1,
            AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var documento = Documento.DeTrabajador(Guid.NewGuid(), tipo.Id, new DateOnly(2025, 12, 1),
            VigenciaDocumento.VenceEl(DateOnly.ParseExact(guardado, "yyyy-MM-dd")));
        var revision = RevisionIaDocumento.Crear(documento.Id, 65, null, null,
            leido is null ? null : DateOnly.ParseExact(leido, "yyyy-MM-dd"), null, "Confianza baja");
        var documentos = new DocumentoRepositorioFalso();
        documentos.Agregar(documento);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);

        var resultado = await CrearHandler(new RevisionesFalsas(revision), documentos, tipos, new UnitOfWorkFalso()).Handle(
            new CorregirRevisionIaDocumentoCommand(revision.Id, emision ?? new DateOnly(2026, 2, 10)), CancellationToken.None);
        return (documento, revision, resultado);
    }

    [Fact]
    public async Task La_correccion_manual_no_puede_cambiar_la_emision_ya_validada()
    {
        var tipo = new TipoDocumento("Formación", 12, true, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var documento = Documento.DeTrabajador(Guid.NewGuid(), tipo.Id, new DateOnly(2025, 1, 1), VigenciaDocumento.NoCaduca);
        var revision = RevisionIaDocumento.Crear(documento.Id, 65, null, null, null, null, "Confianza baja");
        var documentos = new DocumentoRepositorioFalso();
        documentos.Agregar(documento);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);
        var unidad = new UnitOfWorkFalso { ExcepcionAlGuardar = new DocumentoValidadoException(new InvalidOperationException()) };
        var resultado = await CrearHandler(new RevisionesFalsas(revision), documentos, tipos, unidad).Handle(
            new CorregirRevisionIaDocumentoCommand(revision.Id, new DateOnly(2026, 2, 10)), default);
        resultado.Error.Codigo.Should().Be("Documento.EnUso");
    }

    [Fact]
    public async Task No_modifica_ni_resuelve_sin_usuario_identificado()
    {
        var tipo = new TipoDocumento("Formación", 12, true, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var documento = Documento.DeTrabajador(Guid.NewGuid(), tipo.Id, new DateOnly(2025, 1, 1), VigenciaDocumento.NoCaduca);
        var revision = RevisionIaDocumento.Crear(documento.Id, 65, null, null, null, null, "Confianza baja");
        var documentos = new DocumentoRepositorioFalso();
        documentos.Agregar(documento);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);
        var unitOfWork = new UnitOfWorkFalso();

        var resultado = await CrearHandler(new RevisionesFalsas(revision), documentos, tipos, unitOfWork, sinUsuario: true).Handle(
            new CorregirRevisionIaDocumentoCommand(revision.Id, new DateOnly(2026, 2, 10)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("RevisionIa.SinUsuario");
        documento.FechaEmision.Should().Be(new DateOnly(2025, 1, 1));
        revision.Resuelta.Should().BeFalse();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_command_recibe_la_misma_denegacion_de_escritura_que_aplicar_deteccion()
    {
        var behavior = new AutorizacionEscrituraBehavior<CorregirRevisionIaDocumentoCommand, Result>(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Consulta"), new SinSesionPrivilegiada(), new TenantActualFalso());
        var siguienteFueLlamado = false;

        var resultado = await behavior.Handle(new CorregirRevisionIaDocumentoCommand(Guid.NewGuid(), new DateOnly(2026, 2, 10)), _ =>
        {
            siguienteFueLlamado = true;
            return Task.FromResult(Result.Exito());
        }, CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Autorizacion.SoloLectura");
        siguienteFueLlamado.Should().BeFalse("control positivo: la autorización no deja llegar al handler");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Devuelve_no_encontrada_y_no_muta_cuando_el_documento_esta_fuera_de_alcance(bool? resuelta)
    {
        var tipo = new TipoDocumento("Formación", 12, true, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var documento = Documento.DeTrabajador(Guid.NewGuid(), tipo.Id, new DateOnly(2025, 1, 1), VigenciaDocumento.NoCaduca);
        var revision = RevisionIaDocumento.Crear(documento.Id, 65, null, null, null, null, "Confianza baja");
        if (resuelta is true) revision.Resolver();
        var documentos = new DocumentoRepositorioFalso();
        documentos.Agregar(documento);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);
        var unitOfWork = new UnitOfWorkFalso();
        var aprobaciones = new AprobacionesFalsas();

        var revisionId = resuelta.HasValue ? revision.Id : Guid.NewGuid();
        var resultado = await CrearHandler(new RevisionesFalsas(revision), documentos, tipos, unitOfWork,
            aprobaciones: aprobaciones,
            alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [])).Handle(
            new CorregirRevisionIaDocumentoCommand(revisionId, new DateOnly(2026, 2, 10)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("RevisionIa.NoEncontrada");
        resultado.Error.Mensaje.Should().Be("No encontramos esta revisión.");
        documento.FechaEmision.Should().Be(new DateOnly(2025, 1, 1));
        documento.Vigencia.Should().Be(VigenciaDocumento.NoCaduca);
        revision.Resuelta.Should().Be(resuelta is true);
        aprobaciones.Aprobaciones.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Fuera_de_alcance_una_emision_futura_responde_como_una_revision_inexistente()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var tipo = new TipoDocumento("Formación", 12, true, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var documento = Documento.DeTrabajador(Guid.NewGuid(), tipo.Id, new DateOnly(2025, 1, 1), VigenciaDocumento.NoCaduca);
        var revision = RevisionIaDocumento.Crear(documento.Id, 65, null, null, null, null, "Confianza baja");
        var documentos = new DocumentoRepositorioFalso();
        documentos.Agregar(documento);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);
        var unitOfWork = new UnitOfWorkFalso();

        var resultado = await CrearHandler(new RevisionesFalsas(revision), documentos, tipos, unitOfWork,
            alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [])).Handle(
            new CorregirRevisionIaDocumentoCommand(revision.Id, DiaDeNegocio.Hoy().AddDays(1)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("RevisionIa.NoEncontrada");
        documento.FechaEmision.Should().Be(new DateOnly(2025, 1, 1));
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Una_revision_resuelta_cuyo_documento_no_existe_responde_no_encontrada()
    {
        var revision = RevisionIaDocumento.Crear(Guid.NewGuid(), 65, null, null, null, null, "Confianza baja");
        revision.Resolver();
        var unitOfWork = new UnitOfWorkFalso();

        var resultado = await CrearHandler(new RevisionesFalsas(revision), new DocumentoRepositorioFalso(),
            new TiposDocumentoQueryContextFalso(), unitOfWork).Handle(
            new CorregirRevisionIaDocumentoCommand(revision.Id, new DateOnly(2026, 2, 10)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("RevisionIa.NoEncontrada", "sin Documento legible no hay alcance que confirme el estado");
        resultado.Error.Mensaje.Should().Be("No encontramos esta revisión.");
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Dentro_de_cartera_una_revision_ya_resuelta_responde_ya_resuelta_y_no_muta()
    {
        var tipo = new TipoDocumento("Formación", 12, true, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var documento = Documento.DeTrabajador(Guid.NewGuid(), tipo.Id, new DateOnly(2025, 1, 1), VigenciaDocumento.NoCaduca);
        var revision = RevisionIaDocumento.Crear(documento.Id, 65, null, null, null, null, "Confianza baja");
        revision.Resolver();
        var documentos = new DocumentoRepositorioFalso();
        documentos.Agregar(documento);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);
        var unitOfWork = new UnitOfWorkFalso();
        var aprobaciones = new AprobacionesFalsas();

        var resultado = await CrearHandler(new RevisionesFalsas(revision), documentos, tipos, unitOfWork,
            aprobaciones: aprobaciones,
            alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [documento.TrabajadorId!.Value])).Handle(
            new CorregirRevisionIaDocumentoCommand(revision.Id, new DateOnly(2026, 2, 10)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("RevisionIa.YaResuelta", "control positivo: quien sí ve el documento recibe el estado real");
        documento.FechaEmision.Should().Be(new DateOnly(2025, 1, 1));
        aprobaciones.Aprobaciones.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Vehiculo)]
    [InlineData(AmbitoAplicacion.Proyecto)]
    [InlineData(AmbitoAplicacion.Trabajador)]
    public async Task Solo_corrige_documentos_visibles_segun_la_regla_de_la_cola(AmbitoAplicacion ambito)
    {
        var tipo = new TipoDocumento("Certificado", 12, true, 1, ambito, RequisitoDocumental.Si);
        var fechaOriginal = new DateOnly(2025, 1, 1);
        var propietarioId = Guid.NewGuid();
        var documento = ambito switch
        {
            AmbitoAplicacion.Vehiculo => Documento.DeVehiculo(propietarioId, tipo.Id, fechaOriginal, VigenciaDocumento.NoCaduca),
            AmbitoAplicacion.Proyecto => Documento.DeProyecto(propietarioId, tipo.Id, fechaOriginal, VigenciaDocumento.NoCaduca),
            AmbitoAplicacion.Trabajador => Documento.DeTrabajador(propietarioId, tipo.Id, fechaOriginal, VigenciaDocumento.NoCaduca),
            _ => throw new ArgumentOutOfRangeException(nameof(ambito))
        };
        var revision = RevisionIaDocumento.Crear(documento.Id, 65, null, null, null, null, "Confianza baja");
        var auditoria = AuditoriaExtraccionIa.Crear(new string('a', AuditoriaExtraccionIa.LongitudHash),
            "Certificado", "prueba", 1, null, null, 2, 65, null, documento.Id);
        revision.VincularAuditoriaExtraccionIa(auditoria.Id);
        var documentos = new DocumentoRepositorioFalso();
        documentos.Agregar(documento);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);
        var unitOfWork = new UnitOfWorkFalso();
        var aprobaciones = new AprobacionesFalsas();
        var auditorias = new AuditoriaExtraccionIaRepositorioFalso();
        auditorias.Agregar(auditoria);
        var fechaCorregida = new DateOnly(2026, 2, 10);
        var comando = new CorregirRevisionIaDocumentoCommand(revision.Id, fechaCorregida);

        Task<Result> CorregirCon(IAlcanceDatosService alcance) =>
            CrearHandler(new RevisionesFalsas(revision), documentos, tipos, unitOfWork,
                aprobaciones: aprobaciones, auditorias: auditorias, alcance: alcance).Handle(comando, CancellationToken.None);

        var carteraAcotada = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            trabajadorIdsVisibles: [Guid.NewGuid()], vehiculoIdsVisibles: [propietarioId]);
        var denegada = await CorregirCon(carteraAcotada);

        denegada.Error.Codigo.Should().Be("RevisionIa.NoEncontrada");
        documento.FechaEmision.Should().Be(fechaOriginal);
        documento.Vigencia.Should().Be(VigenciaDocumento.NoCaduca);
        revision.Resuelta.Should().BeFalse();
        auditoria.DecisionHumana.Should().BeNull();
        aprobaciones.Aprobaciones.Should().BeEmpty();
        unitOfWork.VecesGuardado.Should().Be(0);

        var visibilidadPermitida = documento.TrabajadorId is { } trabajadorId
            ? new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [trabajadorId])
            : new AlcanceDatosServiceFalso();
        var corregida = await CorregirCon(visibilidadPermitida);
        var denegadaTrasResolver = await CorregirCon(carteraAcotada);

        corregida.EsExitoso.Should().BeTrue();
        denegadaTrasResolver.Error.Codigo.Should().Be("RevisionIa.NoEncontrada");
        documento.FechaEmision.Should().Be(fechaCorregida);
        documento.FechaVencimiento.Should().Be(fechaCorregida.AddMonths(12));
        revision.Resuelta.Should().BeTrue();
        auditoria.DecisionHumana.Should().Be(DecisionHumanaIa.DescartadaManual);
        aprobaciones.Aprobaciones.Should().ContainSingle();
        unitOfWork.VecesGuardado.Should().Be(1);
    }

    private static CorregirRevisionIaDocumentoCommandHandler CrearHandler(
        RevisionesFalsas revisiones, DocumentoRepositorioFalso documentos, TiposDocumentoQueryContextFalso tipos,
        UnitOfWorkFalso unitOfWork, bool sinUsuario = false, AprobacionesFalsas? aprobaciones = null,
        AuditoriaExtraccionIaRepositorioFalso? auditorias = null, IAlcanceDatosService? alcance = null,
        IPublisher? publisher = null) =>
        new(revisiones, documentos, aprobaciones ?? new AprobacionesFalsas(), auditorias ?? new AuditoriaExtraccionIaRepositorioFalso(), tipos,
            alcance ?? new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(sinUsuario ? null : Guid.NewGuid()),
            publisher ?? new PublisherFalso(), unitOfWork);

    private sealed class RevisionesFalsas(params RevisionIaDocumento[] revisiones) : IRevisionIaDocumentoRepository
    {
        private readonly List<RevisionIaDocumento> _revisiones = [.. revisiones];
        public Task<RevisionIaDocumento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(_revisiones.SingleOrDefault(r => r.Id == id));
        public void Agregar(RevisionIaDocumento revision) => _revisiones.Add(revision);
    }

    private sealed class AprobacionesFalsas : IAprobacionDocumentoRepository
    {
        public List<AprobacionDocumento> Aprobaciones { get; } = [];
        public void Agregar(AprobacionDocumento aprobacion) => Aprobaciones.Add(aprobacion);
    }

    private sealed class SinSesionPrivilegiada : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult<SesionPrivilegiadaActiva?>(null);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) => Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }

    private sealed class TenantActualFalso(Guid? tenantId = null) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }
}

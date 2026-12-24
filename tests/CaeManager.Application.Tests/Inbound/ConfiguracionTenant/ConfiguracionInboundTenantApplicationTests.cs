using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Inbound.Configuracion;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ConfiguracionTenant;

/// <summary>
/// Configuración de Inbound del Tenant TCE (IN-40b) con la puerta real <see cref="AutorizacionInbound"/>: la lee y la cambia
/// solo el Administrador del Tenant TCE en su propio Tenant (<see cref="CapacidadInbound.GobernarInbound"/>) y con la línea
/// Inbound vigente. Ni el Gestor CAE, ni el rol Consulta, ni quien opera con una Asignación de Operación, ni el lado del
/// Tenant TEC. Es configuración del Tenant entero: no hay comprobación de cartera que probar. Lo que garantiza la base (RLS,
/// privilegios, índices únicos, cascada), en ConfiguracionInboundTenantBajoRuntimeTests.
/// </summary>
public class ConfiguracionInboundTenantApplicationTests
{
    private static readonly DateTimeOffset Ahora = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    private readonly RepositorioFalso _repositorio = new();
    private readonly UnidadDeTrabajoFalsa _unidad = new();
    private readonly DescarteFalso _descarte = new();
    private readonly Usuario _usuario = new("Administrador", PapelActivo.TenantDeOrigen);

    private CambiarInterruptorCadenaInboundCommandHandler Handler(
        string rol = "Administrador", PapelActivo papel = PapelActivo.TenantDeOrigen, bool lineaInbound = true)
    {
        var usuario = rol == _usuario.Rol && papel == _usuario.Papel ? _usuario : new Usuario(rol, papel);
        return new(_repositorio, usuario, _unidad, _descarte, new RelojFijo(Ahora), new EmisorLinea(lineaInbound),
            new AutorizacionInbound(usuario));
    }

    private static CambiarInterruptorCadenaInboundCommand Comando(
        CadenaInbound cadena = CadenaInbound.DocumentoCaducado, ModoCadena modo = ModoCadena.SoloProponer, int version = 0) =>
        new(cadena, modo, version);

    [Fact]
    public async Task Plazo_de_registros_de_acceso_sin_valor_implicito_con_historial_y_control_de_version()
    {
        var handler = new CambiarPlazoRegistrosAccesoCommandHandler(_repositorio, _usuario, _unidad, _descarte,
            new RelojFijo(Ahora), new EmisorLinea(true), new AutorizacionInbound(_usuario));
        (await handler.Handle(new(null, 0), default)).EsExitoso.Should().BeTrue();
        (await handler.Handle(new(0, 0), default)).EsFallido.Should().BeTrue();
        _repositorio.Altas.Should().Be(0);
        (await handler.Handle(new(90, 0), default)).EsExitoso.Should().BeTrue();
        (await handler.Handle(new(90, 1), default)).EsExitoso.Should().BeTrue();
        (await handler.Handle(new(60, 0), default)).Error.Should().Be(ConfiguracionInboundErrores.Conflicto);
        var guardada = _repositorio.Guardada!;
        var dto = await QueryHandler(new QueryContextFalso([guardada], [.. guardada.Historial]))
            .Handle(new ObtenerConfiguracionInboundQuery(), default);
        dto!.PlazoRegistrosAccesoDias.Should().Be(90);
        dto.NumeroVersion.Should().Be(1);
        dto.Historial.Single().ValorAnterior.Should().Be("SinConfigurar");
        (await handler.Handle(new(null, 1), default)).EsExitoso.Should().BeTrue();
        _repositorio.Guardada!.PlazoRegistrosAccesoDias.Should().BeNull();
        _unidad.Guardados.Should().Be(2);
    }

    [Fact]
    public async Task La_subcontratacion_comparte_version_con_las_cadenas_y_rechaza_una_pantalla_antigua()
    {
        var handler = new CambiarAltaSubcontratacionCommandHandler(_repositorio, _usuario, _unidad, _descarte,
            new RelojFijo(Ahora), new EmisorLinea(true), new AutorizacionInbound(_usuario));
        (await handler.Handle(new(ModoAltaSubcontratacion.RequiereConfirmacion, 0), default)).EsExitoso.Should().BeTrue();
        _repositorio.Altas.Should().Be(0);
        (await Handler().Handle(Comando(), default)).EsExitoso.Should().BeTrue();
        (await handler.Handle(new(ModoAltaSubcontratacion.Directa, 0), default)).Error.Should().Be(ConfiguracionInboundErrores.Conflicto);
        (await handler.Handle(new(ModoAltaSubcontratacion.Directa, 1), default)).EsExitoso.Should().BeTrue();
        var guardada = _repositorio.Guardada!;
        var dto = await QueryHandler(new QueryContextFalso([guardada], [.. guardada.Historial]))
            .Handle(new ObtenerConfiguracionInboundQuery(), default);
        dto!.AltaSubcontratacion.Should().Be(ModoAltaSubcontratacion.Directa);
        dto.NumeroVersion.Should().Be(2);
        dto.Historial.First().Ajuste.Should().Be("AltaSubcontratacion");
        dto.AltaPorCif.Should().Be(ModoAltaPorCif.ConAceptacion);
        _unidad.Guardados.Should().Be(2);
    }

    [Theory]
    [InlineData("GestorCae", PapelActivo.TenantDeOrigen, true)]
    [InlineData("Consulta", PapelActivo.TenantDeOrigen, true)]
    [InlineData("Administrador", PapelActivo.Inbound, true)]
    [InlineData("Administrador", PapelActivo.TenantDeOrigen, false)]
    public async Task Solo_el_gobierno_del_Tenant_TCE_con_linea_vigente_cambia_la_subcontratacion(string rol, PapelActivo papel, bool linea)
    {
        var usuario = new Usuario(rol, papel);
        var handler = new CambiarAltaSubcontratacionCommandHandler(_repositorio, usuario, _unidad, _descarte,
            new RelojFijo(Ahora), new EmisorLinea(linea), new AutorizacionInbound(usuario));
        (await handler.Handle(new(ModoAltaSubcontratacion.Directa, 0), default)).EsExitoso.Should().BeFalse();
        _repositorio.Altas.Should().Be(0);
        _unidad.Guardados.Should().Be(0);
    }

    private CambiarRechazoNoVisualizablesCommandHandler HandlerRechazo(Usuario usuario, bool linea = true) =>
        new(_repositorio, usuario, _unidad, _descarte, new RelojFijo(Ahora), new EmisorLinea(linea), new AutorizacionInbound(usuario));

    [Fact]
    public async Task El_rechazo_de_no_visualizables_comparte_version_con_las_cadenas_y_rechaza_una_pantalla_antigua()
    {
        var handler = HandlerRechazo(_usuario);
        (await handler.Handle(new(false, 0), default)).EsExitoso.Should().BeTrue();
        _repositorio.Altas.Should().Be(0, "ya estaba desactivado: no hay cambio que guardar");
        (await Handler().Handle(Comando(), default)).EsExitoso.Should().BeTrue();
        (await handler.Handle(new(true, 0), default)).Error.Should().Be(ConfiguracionInboundErrores.Conflicto);
        _repositorio.Guardada!.RechazarAutomaticamenteDocumentosNoVisualizables.Should().BeFalse();
        (await handler.Handle(new(true, 1), default)).EsExitoso.Should().BeTrue();
        var guardada = _repositorio.Guardada!;
        var dto = await QueryHandler(new QueryContextFalso([guardada], [.. guardada.Historial]))
            .Handle(new ObtenerConfiguracionInboundQuery(), default);
        dto!.RechazarAutomaticamenteDocumentosNoVisualizables.Should().BeTrue();
        dto.NumeroVersion.Should().Be(2);
        dto.Historial.First().Should().BeEquivalentTo(new
        {
            Ajuste = "RechazoNoVisualizables", ValorAnterior = "Desactivado", ValorNuevo = "Activado", CambiadoPorUsuarioId = _usuario.Id,
        });
        _unidad.Guardados.Should().Be(2);
    }

    [Theory]
    [InlineData("GestorCae", PapelActivo.TenantDeOrigen)]
    [InlineData("DireccionCae", PapelActivo.TenantDeOrigen)]
    [InlineData("Consulta", PapelActivo.TenantDeOrigen)]
    [InlineData("Administrador", PapelActivo.Inbound)]
    [InlineData("Administrador", PapelActivo.Outbound)]
    [InlineData("GestorCae", PapelActivo.Inbound)]
    public async Task Sin_GobernarInbound_no_se_cambia_el_rechazo_de_no_visualizables(string rol, PapelActivo papel)
    {
        var resultado = await HandlerRechazo(new Usuario(rol, papel)).Handle(new(true, 0), default);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _repositorio.Lecturas.Should().Be(0);
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Sin_la_linea_Inbound_vigente_no_se_cambia_el_rechazo_de_no_visualizables()
    {
        var resultado = await HandlerRechazo(_usuario, linea: false).Handle(new(true, 0), default);

        resultado.Error.Should().Be(ConfiguracionInboundErrores.SinLineaInbound);
        _repositorio.Lecturas.Should().Be(0);
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public void El_validador_del_rechazo_de_no_visualizables_no_admite_una_version_negativa()
    {
        var validador = new CambiarRechazoNoVisualizablesCommandValidator();

        validador.Validate(new CambiarRechazoNoVisualizablesCommand(true, -1)).IsValid.Should().BeFalse();
        validador.Validate(new CambiarRechazoNoVisualizablesCommand(true, 0)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task El_primer_cambio_da_de_alta_la_configuracion_con_la_version_1_y_su_historial()
    {
        var resultado = await Handler().Handle(Comando(), default);

        resultado.EsExitoso.Should().BeTrue();
        _repositorio.Altas.Should().Be(1);
        _unidad.Guardados.Should().Be(1);
        var guardada = _repositorio.Guardada!;
        guardada.NumeroVersion.Should().Be(1);
        guardada.ModoDe(CadenaInbound.DocumentoCaducado).Should().Be(ModoCadena.SoloProponer);
        Enum.GetValues<CadenaInbound>().Where(c => c != CadenaInbound.DocumentoCaducado)
            .Should().OnlyContain(c => guardada.ModoDe(c) == ModoCadena.Apagada, "solo cambia la cadena pedida");
        var cambio = guardada.Historial.Should().ContainSingle().Subject;
        cambio.VersionAnterior.Should().Be(0);
        cambio.VersionNueva.Should().Be(1);
        cambio.Ajuste.Should().Be("C-1");
        cambio.ValorAnterior.Should().Be(nameof(ModoCadena.Apagada));
        cambio.ValorNuevo.Should().Be(nameof(ModoCadena.SoloProponer));
        cambio.CambiadoPorUsuarioId.Should().Be(_usuario.Id);
        cambio.CambiadoEnUtc.Should().Be(Ahora.UtcDateTime);
    }

    [Fact]
    public async Task Un_cambio_sobre_la_version_vista_sube_la_version_y_anade_su_fila_sin_dar_otra_alta()
    {
        await Handler().Handle(Comando(), default);

        var resultado = await Handler().Handle(Comando(CadenaInbound.CierreDelDia, ModoCadena.Activa, version: 1), default);

        resultado.EsExitoso.Should().BeTrue();
        _repositorio.Altas.Should().Be(1);
        _unidad.Guardados.Should().Be(2);
        _repositorio.Guardada!.NumeroVersion.Should().Be(2);
        _repositorio.Guardada.Historial.Select(h => (h.VersionNueva, h.Ajuste, h.ValorNuevo))
            .Should().Equal((1, "C-1", "SoloProponer"), (2, "C-10", "Activa"));
    }

    [Fact]
    public async Task Con_una_version_obsoleta_es_conflicto_y_no_guarda_ni_deja_historial()
    {
        await Handler().Handle(Comando(), default);

        var resultado = await Handler().Handle(Comando(CadenaInbound.CierreDelDia, ModoCadena.Activa, version: 0), default);

        resultado.Error.Should().Be(ConfiguracionInboundErrores.Conflicto);
        _repositorio.Guardada!.NumeroVersion.Should().Be(1);
        _repositorio.Guardada.ModoDe(CadenaInbound.CierreDelDia).Should().Be(ModoCadena.Apagada);
        _repositorio.Guardada.Historial.Should().ContainSingle("el cambio rechazado no deja fila");
        _unidad.Guardados.Should().Be(1);
    }

    [Fact]
    public async Task Con_una_version_que_no_existe_todavia_es_conflicto_y_no_da_de_alta()
    {
        var resultado = await Handler().Handle(Comando(version: 3), default);

        resultado.Error.Should().Be(ConfiguracionInboundErrores.Conflicto);
        _repositorio.Altas.Should().Be(0);
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Poner_el_modo_que_ya_tiene_no_guarda_nada()
    {
        var resultado = await Handler().Handle(Comando(modo: ModoCadena.Apagada), default);

        resultado.EsExitoso.Should().BeTrue();
        _repositorio.Altas.Should().Be(0, "la de por omisión no se guarda: una fila existe porque hubo un cambio");
        _unidad.Guardados.Should().Be(0);
    }

    [Theory]
    [InlineData("GestorCae", PapelActivo.TenantDeOrigen)]
    [InlineData("DireccionCae", PapelActivo.TenantDeOrigen)]
    [InlineData("Consulta", PapelActivo.TenantDeOrigen)]
    [InlineData("Administrador", PapelActivo.Inbound)]
    [InlineData("Administrador", PapelActivo.Outbound)]
    [InlineData("GestorCae", PapelActivo.Inbound)]
    public async Task Sin_GobernarInbound_se_rechaza_sin_tocar_nada(string rol, PapelActivo papel)
    {
        var resultado = await Handler(rol, papel).Handle(Comando(), default);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _repositorio.Lecturas.Should().Be(0);
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task El_Administrador_de_un_Tenant_sin_la_linea_Inbound_vigente_no_la_cambia()
    {
        // El Administrador de un Tenant TEC en su propio Tenant tiene el papel de origen: lo que lo separa de un Tenant TCE es
        // la línea Inbound.
        var resultado = await Handler(lineaInbound: false).Handle(Comando(), default);

        resultado.Error.Should().Be(ConfiguracionInboundErrores.SinLineaInbound);
        _repositorio.Lecturas.Should().Be(0);
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Dos_primeras_altas_a_la_vez_se_responden_como_conflicto()
    {
        _unidad.ExcepcionAlGuardar = new DbUpdateException("duplicada", new ErrorDeBase("23505"));

        var resultado = await Handler().Handle(Comando(), default);

        resultado.Error.Should().Be(ConfiguracionInboundErrores.Conflicto);
        _descarte.Descartes.Should().Be(1);
    }

    [Fact]
    public async Task Dos_cambios_sobre_la_misma_version_a_la_vez_se_responden_como_conflicto()
    {
        await Handler().Handle(Comando(), default);
        _unidad.ExcepcionAlGuardar = new DbUpdateConcurrencyException("otro cambio");

        var resultado = await Handler().Handle(Comando(CadenaInbound.CierreDelDia, ModoCadena.Activa, version: 1), default);

        resultado.Error.Should().Be(ConfiguracionInboundErrores.Conflicto);
        _descarte.Descartes.Should().Be(1);
    }

    [Fact]
    public async Task Otro_fallo_de_la_base_no_se_disfraza_de_conflicto()
    {
        _unidad.ExcepcionAlGuardar = new DbUpdateException("permiso", new ErrorDeBase("42501"));

        await FluentActions.Awaiting(() => Handler().Handle(Comando(), default)).Should().ThrowAsync<DbUpdateException>();
        _descarte.Descartes.Should().Be(0);
    }

    [Fact]
    public async Task Un_modo_fuera_de_la_lista_se_responde_como_invalido_sin_guardar()
    {
        var resultado = await Handler().Handle(Comando(modo: (ModoCadena)99), default);

        resultado.Error.Codigo.Should().Be("ConfiguracionInbound.Invalida");
        _repositorio.Altas.Should().Be(0);
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Una_cadena_fuera_de_la_lista_que_salte_el_validador_se_responde_como_invalida_sin_guardar()
    {
        var resultado = await Handler().Handle(Comando((CadenaInbound)0), default);

        resultado.Error.Codigo.Should().Be("ConfiguracionInbound.Invalida");
        _repositorio.Altas.Should().Be(0);
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public void El_validador_rechaza_una_cadena_o_un_modo_fuera_de_su_lista_y_una_version_negativa()
    {
        var validador = new CambiarInterruptorCadenaInboundCommandValidator();

        validador.Validate(Comando((CadenaInbound)0)).IsValid.Should().BeFalse("las cadenas van de C-1 a C-10");
        validador.Validate(Comando((CadenaInbound)11)).IsValid.Should().BeFalse();
        validador.Validate(Comando(modo: (ModoCadena)3)).IsValid.Should().BeFalse();
        validador.Validate(Comando(version: -1)).IsValid.Should().BeFalse();
        validador.Validate(Comando(CadenaInbound.CierreDelDia, ModoCadena.Activa, 0)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task La_lectura_sin_fila_guardada_devuelve_los_valores_por_omision_con_version_0()
    {
        var dto = await QueryHandler(new QueryContextFalso([], [])).Handle(new ObtenerConfiguracionInboundQuery(), default);

        dto.Should().NotBeNull();
        dto!.EsPorOmision.Should().BeTrue();
        dto.NumeroVersion.Should().Be(0, "es la que el comando espera para dar de alta la primera");
        dto.Cadenas.Select(c => c.Codigo).Should().Equal(Enumerable.Range(1, 10).Select(n => $"C-{n}"));
        dto.Cadenas.Should().OnlyContain(c => c.Modo == ModoCadena.Apagada);
        dto.AltaPorCif.Should().Be(ModoAltaPorCif.ConAceptacion);
        dto.AltaSubcontratacion.Should().Be(ModoAltaSubcontratacion.RequiereConfirmacion);
        dto.RechazarAutomaticamenteDocumentosNoVisualizables.Should().BeFalse();
        dto.Historial.Should().BeEmpty();
    }

    [Fact]
    public async Task La_lectura_devuelve_la_guardada_y_su_historial_del_mas_reciente_al_mas_antiguo()
    {
        var guardada = ConfiguracionInboundTenant.PorOmision();
        guardada.CambiarModo(CadenaInbound.ContratoFinalizado, ModoCadena.SoloProponer, _usuario.Id, Ahora.UtcDateTime);
        guardada.CambiarModo(CadenaInbound.ContratoFinalizado, ModoCadena.Activa, _usuario.Id, Ahora.UtcDateTime.AddMinutes(1));
        var deOtraConfiguracion = ConfiguracionInboundTenant.PorOmision();
        deOtraConfiguracion.CambiarModo(CadenaInbound.CierreDelDia, ModoCadena.Activa, Guid.NewGuid(), Ahora.UtcDateTime);

        var dto = await QueryHandler(new QueryContextFalso([guardada], [.. guardada.Historial, .. deOtraConfiguracion.Historial]))
            .Handle(new ObtenerConfiguracionInboundQuery(), default);

        dto!.EsPorOmision.Should().BeFalse();
        dto.NumeroVersion.Should().Be(2);
        dto.Cadenas.Single(c => c.Cadena == CadenaInbound.ContratoFinalizado).Modo.Should().Be(ModoCadena.Activa);
        dto.Historial.Select(h => (h.VersionNueva, h.ValorAnterior, h.ValorNuevo))
            .Should().Equal((2, "SoloProponer", "Activa"), (1, "Apagada", "SoloProponer"));
        dto.Historial.Should().OnlyContain(h => h.Ajuste == "C-2" && h.CambiadoPorUsuarioId == _usuario.Id);
    }

    [Fact]
    public async Task El_historial_continua_por_version_sin_repetir_ni_saltar_cambios_si_se_inserta_otro()
    {
        var guardada = ConfiguracionInboundTenant.PorOmision();
        for (var version = 1; version <= 101; version++)
            guardada.CambiarModo(CadenaInbound.ContratoFinalizado, version % 2 == 1 ? ModoCadena.Activa : ModoCadena.Apagada,
                _usuario.Id, Ahora.UtcDateTime);
        var otra = ConfiguracionInboundTenant.PorOmision();
        otra.CambiarModo(CadenaInbound.CierreDelDia, ModoCadena.Activa, Guid.NewGuid(), Ahora.UtcDateTime);
        List<CambioConfiguracionInbound> cambios = [.. guardada.Historial, .. otra.Historial];
        var consulta = QueryHandler(new QueryContextFalso([guardada], cambios));

        var primera = await consulta.Handle(new ObtenerConfiguracionInboundQuery(), default);
        primera!.Historial.Select(c => c.VersionNueva).Should().Equal(Enumerable.Range(2, 100).Reverse());

        guardada.CambiarModo(CadenaInbound.ContratoFinalizado, ModoCadena.Apagada, _usuario.Id, Ahora.UtcDateTime);
        cambios.Add(guardada.Historial[^1]);
        var segunda = await consulta.Handle(new ObtenerConfiguracionInboundQuery
        {
            AntesDeVersion = primera.Historial[^1].VersionNueva,
        }, default);

        segunda!.NumeroVersion.Should().Be(102);
        segunda.Historial.Should().ContainSingle().Which.VersionNueva.Should().Be(1);
        segunda.Historial.Single().CambiadoPorUsuarioId.Should().Be(_usuario.Id);
    }

    [Theory]
    [InlineData("GestorCae", PapelActivo.TenantDeOrigen, true)]
    [InlineData("Consulta", PapelActivo.TenantDeOrigen, true)]
    [InlineData("Administrador", PapelActivo.Outbound, true)]
    [InlineData("Administrador", PapelActivo.Inbound, true)]
    [InlineData("Administrador", PapelActivo.TenantDeOrigen, false)]
    public async Task La_lectura_es_nula_sin_GobernarInbound_o_sin_la_linea_Inbound(string rol, PapelActivo papel, bool lineaInbound)
    {
        var guardada = ConfiguracionInboundTenant.PorOmision();
        guardada.CambiarModo(CadenaInbound.CierreDelDia, ModoCadena.Activa, _usuario.Id, Ahora.UtcDateTime);

        var contexto = new QueryContextFalso([guardada], [.. guardada.Historial]);

        var dto = await QueryHandler(contexto, new Usuario(rol, papel), lineaInbound)
            .Handle(new ObtenerConfiguracionInboundQuery(), default);

        dto.Should().BeNull();
        contexto.Lecturas.Should().Be(0, "la capacidad y la línea se comprueban antes de leer la base");
    }

    private ObtenerConfiguracionInboundQueryHandler QueryHandler(
        QueryContextFalso contexto, Usuario? usuario = null, bool lineaInbound = true) =>
        new(contexto, new AutorizacionInbound(usuario ?? _usuario), new EmisorLinea(lineaInbound));

    private sealed class Usuario(string? rol, PapelActivo papel) : ICurrentUserService
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string? Rol => rol;
        public PapelActivo Papel => papel;

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Id);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    /// <summary>Responde <see cref="LineaInboundVigenteQuery"/>; cualquier otra petición es un error del handler.</summary>
    private sealed class EmisorLinea(bool vigente) : ISender
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            request is LineaInboundVigenteQuery
                ? Task.FromResult((TResponse)(object)vigente)
                : throw new NotSupportedException(request.GetType().Name);

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class RepositorioFalso : IConfiguracionInboundTenantRepository
    {
        public ConfiguracionInboundTenant? Guardada { get; private set; }
        public int Altas { get; private set; }
        public int Lecturas { get; private set; }

        public Task<ConfiguracionInboundTenant?> ObtenerAsync(CancellationToken cancellationToken = default)
        {
            Lecturas++;
            return Task.FromResult(Guardada);
        }

        public void Agregar(ConfiguracionInboundTenant configuracion)
        {
            Guardada = configuracion;
            Altas++;
        }
    }

    private sealed class QueryContextFalso(
        List<ConfiguracionInboundTenant> configuraciones, List<CambioConfiguracionInbound> cambios) : IConfiguracionInboundQueryContext
    {
        /// <summary>Accesos a cualquiera de las dos tablas: un rechazo no lee la base.</summary>
        public int Lecturas { get; private set; }

        public IQueryable<ConfiguracionInboundTenant> ConfiguracionesInboundTenant
        {
            get
            {
                Lecturas++;
                return new TestAsyncQueryable<ConfiguracionInboundTenant>(configuraciones.AsQueryable());
            }
        }

        public IQueryable<CambioConfiguracionInbound> CambiosConfiguracionInbound
        {
            get
            {
                Lecturas++;
                return new TestAsyncQueryable<CambioConfiguracionInbound>(cambios.AsQueryable());
            }
        }
    }

    private sealed class ErrorDeBase(string sqlState) : System.Data.Common.DbException("error de base")
    {
        public override string? SqlState { get; } = sqlState;
    }

    private sealed class UnidadDeTrabajoFalsa : IUnitOfWork
    {
        public Exception? ExcepcionAlGuardar { get; set; }
        public int Guardados { get; private set; }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (ExcepcionAlGuardar is { } excepcion)
                throw excepcion;
            Guardados++;
            return Task.FromResult(1);
        }
    }

    private sealed class DescarteFalso : IDescarteCambiosPendientes
    {
        public int Descartes { get; private set; }

        public void DescartarCambiosPendientes() => Descartes++;
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}

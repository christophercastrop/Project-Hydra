using CaeManager.Application.Common;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Tests.Inbound.AutorizacionesLectura;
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

    private readonly AdministradoresDelTenantFalsos _cuentas = new();
    private readonly TenantActualFijoFalso _tenant;

    public ConfiguracionInboundTenantApplicationTests()
    {
        _tenant = new(_usuario.Origen);
        _cuentas.Con(_usuario.Id, _usuario.Origen);
    }

    [Fact]
    public async Task Revalidacion_solo_para_el_cliente_empresarial_del_contrato_y_con_la_version_vista()
    {
        var contratos = new ContratosAccesoQueryContextFalso();
        ContratoAcceso Crear()
        {
            var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                new DateOnly(2026, 3, 1), null, null);
            typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(contrato, _usuario.Origen);
            contratos.ListaContratos.Add(contrato);
            return contrato;
        }
        var a = Crear();
        var b = Crear();
        _repositorio.Contratos = contratos;
        var handler = Handler();
        (await handler.Handle(CambiarInterruptorCadenaInboundCommand.ParaIdentidad(a.Id, b.ClienteEmpresarialId, true, 0), default)).EsFallido.Should().BeTrue();
        (await handler.Handle(CambiarInterruptorCadenaInboundCommand.ParaIdentidad(a.Id, a.ClienteEmpresarialId, true, 0), default)).EsExitoso.Should().BeTrue();
        (await handler.Handle(CambiarInterruptorCadenaInboundCommand.ParaIdentidad(b.Id, b.ClienteEmpresarialId, true, 0), default)).Error.Should().Be(ConfiguracionInboundErrores.Conflicto);
        var guardada = _repositorio.Guardada!;
        guardada.RevalidaAlCambiarIdentidad(a.ClienteEmpresarialId).Should().BeTrue();
        guardada.RevalidaAlCambiarIdentidad(b.ClienteEmpresarialId).Should().BeFalse();
        _repositorio.AlLeer = () => _cuentas.Retirar(_usuario.Id, _usuario.Origen);
        (await handler.Handle(CambiarInterruptorCadenaInboundCommand.ParaIdentidad(a.Id, a.ClienteEmpresarialId, false, 1), default)).EsFallido.Should().BeTrue();
        guardada.NumeroVersion.Should().Be(1);
    }

    private CambiarInterruptorCadenaInboundCommandHandler Handler(
        string rol = "Administrador", PapelActivo papel = PapelActivo.TenantDeOrigen, bool lineaInbound = true)
    {
        var usuario = rol == _usuario.Rol && papel == _usuario.Papel ? _usuario : new Usuario(rol, papel);
        return new(_repositorio, usuario, _unidad, _descarte, new RelojFijo(Ahora), new EmisorLinea(lineaInbound),
            new AutorizacionInbound(usuario), _tenant, _cuentas);
    }

    private static CambiarInterruptorCadenaInboundCommand Comando(
        CadenaInbound cadena = CadenaInbound.DocumentoCaducado, ModoCadena modo = ModoCadena.SoloProponer, int version = 0) =>
        new(cadena, modo, version);

    [Theory]
    [InlineData("cadena")]
    [InlineData("plazo")]
    [InlineData("alta")]
    public async Task Retirar_la_cuenta_al_leer_impide_modificar_la_version_y_el_historial(string ajuste)
    {
        (await Handler().Handle(Comando(), default)).EsExitoso.Should().BeTrue();
        _repositorio.AlLeer = () => _cuentas.Retirar(_usuario.Id, _usuario.Origen);
        var reloj = new RelojFijo(Ahora);
        var linea = new EmisorLinea(true);
        var puerta = new AutorizacionInbound(_usuario);
        var resultado = ajuste switch
        {
            "cadena" => await Handler().Handle(Comando(modo: ModoCadena.Activa, version: 1), default),
            "plazo" => await new CambiarPlazoRegistrosAccesoCommandHandler(_repositorio, _usuario, _unidad,
                _descarte, reloj, linea, puerta, _tenant, _cuentas).Handle(new(30, 1), default),
            "alta" => await new CambiarAltaSubcontratacionCommandHandler(_repositorio, _usuario, _unidad,
                _descarte, reloj, linea, puerta, _tenant, _cuentas).Handle(new(ModoAltaSubcontratacion.Directa, 1), default),
            _ => throw new ArgumentOutOfRangeException(nameof(ajuste)),
        };
        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _repositorio.Guardada!.NumeroVersion.Should().Be(1);
        _repositorio.Guardada!.Historial.Should().ContainSingle();
        _unidad.Guardados.Should().Be(1);
    }

    [Fact]
    public async Task La_cuenta_de_otro_Tenant_no_gobierna_aunque_la_sesion_conserve_el_papel_de_origen()
    {
        _usuario.Origen = Guid.NewGuid();
        _cuentas.Con(_usuario.Id, _usuario.Origen);
        (await Handler().Handle(Comando(), default)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _repositorio.Altas.Should().Be(0);
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Plazo_de_registros_de_acceso_sin_valor_implicito_con_historial_y_control_de_version()
    {
        var handler = new CambiarPlazoRegistrosAccesoCommandHandler(_repositorio, _usuario, _unidad, _descarte,
            new RelojFijo(Ahora), new EmisorLinea(true), new AutorizacionInbound(_usuario), _tenant, _cuentas);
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
            new RelojFijo(Ahora), new EmisorLinea(true), new AutorizacionInbound(_usuario), _tenant, _cuentas);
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
        var usuario = new Usuario(rol, papel) { Origen = _usuario.Origen };
        _cuentas.Con(usuario.Id, usuario.Origen);
        var handler = new CambiarAltaSubcontratacionCommandHandler(_repositorio, usuario, _unidad, _descarte,
            new RelojFijo(Ahora), new EmisorLinea(linea), new AutorizacionInbound(usuario), _tenant, _cuentas);
        var resultado = await handler.Handle(new(ModoAltaSubcontratacion.Directa, 0), default);
        resultado.Error.Should().Be(linea ? AutorizacionInboundErrores.SinCapacidad : ConfiguracionInboundErrores.SinLineaInbound);
        _repositorio.Lecturas.Should().Be(0);
        _repositorio.Altas.Should().Be(0);
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Retirar_la_linea_Inbound_durante_la_lectura_impide_cambiar_la_configuracion()
    {
        (await Handler().Handle(Comando(), default)).EsExitoso.Should().BeTrue();
        var linea = new EmisorLinea(true);
        _repositorio.AlLeer = () => linea.Vigente = false;
        var handler = new CambiarAltaSubcontratacionCommandHandler(_repositorio, _usuario, _unidad, _descarte,
            new RelojFijo(Ahora), linea, new AutorizacionInbound(_usuario), _tenant, _cuentas);

        var resultado = await handler.Handle(new(ModoAltaSubcontratacion.Directa, 1), default);

        resultado.Error.Should().Be(ConfiguracionInboundErrores.SinLineaInbound);
        _repositorio.Guardada!.NumeroVersion.Should().Be(1);
        _repositorio.Guardada!.Historial.Should().ContainSingle();
        _unidad.Guardados.Should().Be(1);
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
        public Guid Origen { get; set; } = Guid.NewGuid();
        public string? Rol => rol;
        public PapelActivo Papel => papel;

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Id);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Origen);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    /// <summary>Responde <see cref="LineaInboundVigenteQuery"/>; cualquier otra petición es un error del handler.</summary>
    private sealed class EmisorLinea(bool vigente) : ISender
    {
        public bool Vigente { get; set; } = vigente;

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            request is LineaInboundVigenteQuery
                ? Task.FromResult((TResponse)(object)Vigente)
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
        public ContratosAccesoQueryContextFalso Contratos { get; set; } = new();
        public Task<bool> CorrespondeAlContratoAsync(Guid propietario, Guid contratoId, Guid clienteEmpresarialId, CancellationToken ct) =>
            Task.FromResult(Contratos.ListaContratos.Any(c => c.TenantId == propietario && c.Id == contratoId
                && c.ClienteEmpresarialId == clienteEmpresarialId));

        public ConfiguracionInboundTenant? Guardada { get; private set; }
        public int Altas { get; private set; }
        public int Lecturas { get; private set; }

        public Action? AlLeer { get; set; }

        public Task<ConfiguracionInboundTenant?> ObtenerAsync(CancellationToken cancellationToken = default)
        {
            Lecturas++;
            AlLeer?.Invoke();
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

using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.PlantillasCredencial;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Inbound.AccesoFisico;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// Plantilla de credencial del Tenant TCE (AF-16a) con la puerta real <see cref="AutorizacionInbound"/>: escribe la
/// configuración el lado de gestión del Tenant TCE con alcance del Tenant entero; el rol Control de acceso y el lado del
/// Tenant TEC (papel Outbound) no. Lo que garantiza la base (RLS, CHECK de lista blanca, índice único), en
/// PlantillasCredencialBajoRuntimeTests.
/// </summary>
public class PlantillaCredencialTests
{
    private static readonly DateTimeOffset Ahora = new(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);

    private readonly RepositorioFalso _repositorio = new();
    private readonly UnidadDeTrabajoFalsa _unidad = new();
    private readonly DescarteFalso _descarte = new();

    private CrearOActualizarPlantillaCredencialCommandHandler Handler(
        string rol = "GestorCae", PapelActivo papel = PapelActivo.TenantDeOrigen, bool tenantEntero = true)
    {
        var usuario = new Usuario(rol, papel);
        return new(_repositorio, new AlcanceDatosServiceFalso(tieneAccesoTotal: tenantEntero), usuario, _unidad, _descarte,
            new RelojFijo(Ahora), new AutorizacionInbound(usuario));
    }

    private static CrearOActualizarPlantillaCredencialCommand Comando(string? texto = null, params CampoOpcionalCredencial[] campos) =>
        new(campos, texto, null);

    private CrearOActualizarPlantillaCredencialCommand Edicion(string? texto = null, params CampoOpcionalCredencial[] campos) =>
        new(campos, texto, _repositorio.Guardada!.Version);

    [Theory]
    [InlineData("GestorCae", PapelActivo.TenantDeOrigen)]
    [InlineData("Administrador", PapelActivo.TenantDeOrigen)]
    [InlineData("CoordinadorCae", PapelActivo.Inbound)]
    public async Task El_lado_de_gestion_del_Tenant_TCE_crea_la_plantilla(string rol, PapelActivo papel)
    {
        var resultado = await Handler(rol, papel).Handle(
            Comando(null, CampoOpcionalCredencial.Foto, CampoOpcionalCredencial.EmpresaContratista), default);

        resultado.EsExitoso.Should().BeTrue();
        _repositorio.Guardada.Should().NotBeNull();
        _repositorio.Guardada!.CamposOpcionales.Should().Equal(
            CampoOpcionalCredencial.Foto, CampoOpcionalCredencial.EmpresaContratista);
        _unidad.Guardados.Should().Be(1);
    }

    [Fact]
    public async Task El_rol_Control_de_acceso_no_escribe_la_plantilla()
    {
        var resultado = await Handler("ControlAcceso").Handle(Comando(null, CampoOpcionalCredencial.Foto), default);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _repositorio.Guardada.Should().BeNull();
        _unidad.Guardados.Should().Be(0);
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("GestorCae")]
    public async Task El_lado_del_Tenant_TEC_no_escribe_la_plantilla(string rol)
    {
        var resultado = await Handler(rol, PapelActivo.Outbound).Handle(Comando(null, CampoOpcionalCredencial.Foto), default);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Consulta_no_escribe_la_plantilla()
    {
        var resultado = await Handler("Consulta").Handle(Comando(null, CampoOpcionalCredencial.Foto), default);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
    }

    [Fact]
    public async Task Una_cartera_acotada_no_cambia_la_plantilla_del_Tenant_entero()
    {
        var resultado = await Handler(tenantEntero: false).Handle(Comando(null, CampoOpcionalCredencial.Foto), default);

        resultado.Error.Should().Be(PlantillaCredencialErrores.SinAlcance);
        _repositorio.Guardada.Should().BeNull();
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Actualiza_la_plantilla_existente_en_vez_de_crear_otra()
    {
        await Handler().Handle(Comando(null, CampoOpcionalCredencial.Foto), default);
        var primera = _repositorio.Guardada;

        var resultado = await Handler().Handle(Edicion("Casco obligatorio", CampoOpcionalCredencial.TextoLibre), default);

        resultado.EsExitoso.Should().BeTrue();
        _repositorio.Altas.Should().Be(1);
        _repositorio.Guardada.Should().BeSameAs(primera);
        primera!.CamposOpcionales.Should().Equal(CampoOpcionalCredencial.TextoLibre);
        primera.TextoLibre.Should().Be("Casco obligatorio");
    }

    [Fact]
    public async Task Un_campo_fuera_de_la_lista_cerrada_se_responde_como_invalido()
    {
        var resultado = await Handler().Handle(Comando(null, (CampoOpcionalCredencial)99), default);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Codigo.Should().Be("PlantillaCredencial.Invalida");
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Dos_altas_a_la_vez_se_responden_como_conflicto()
    {
        _unidad.ExcepcionAlGuardar = new DbUpdateException("duplicada", new ErrorDeBase("23505"));

        var resultado = await Handler().Handle(Comando(null, CampoOpcionalCredencial.Foto), default);

        resultado.Error.Should().Be(PlantillaCredencialErrores.Conflicto);
        _descarte.Descartes.Should().Be(1);
    }

    [Fact]
    public async Task Dos_ediciones_sobre_la_misma_version_a_la_vez_se_responden_como_conflicto()
    {
        await Handler().Handle(Comando(null, CampoOpcionalCredencial.Foto), default);
        _unidad.ExcepcionAlGuardar = new DbUpdateConcurrencyException("otra edición");

        var resultado = await Handler().Handle(Edicion(null, CampoOpcionalCredencial.FechaValidez), default);

        resultado.Error.Should().Be(PlantillaCredencialErrores.Conflicto);
        _descarte.Descartes.Should().Be(1);
    }

    [Fact]
    public async Task Editar_con_una_version_que_ya_no_es_la_guardada_es_conflicto_y_no_pisa()
    {
        await Handler().Handle(Comando(null, CampoOpcionalCredencial.Foto), default);

        var resultado = await Handler().Handle(
            new CrearOActualizarPlantillaCredencialCommand([CampoOpcionalCredencial.FechaValidez], null, Guid.NewGuid()), default);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _repositorio.Guardada!.CamposOpcionales.Should().Equal(CampoOpcionalCredencial.Foto);
        _unidad.Guardados.Should().Be(1);
    }

    [Fact]
    public async Task Crear_cuando_otra_persona_ya_guardo_una_es_conflicto_y_no_pisa()
    {
        await Handler().Handle(Comando(null, CampoOpcionalCredencial.Foto), default);

        var resultado = await Handler().Handle(Comando(null, CampoOpcionalCredencial.FechaValidez), default);

        resultado.Error.Should().Be(PlantillaCredencialErrores.Conflicto);
        _repositorio.Guardada!.CamposOpcionales.Should().Equal(CampoOpcionalCredencial.Foto);
        _unidad.Guardados.Should().Be(1);
    }

    [Fact]
    public async Task Editar_una_plantilla_que_no_existe_es_conflicto()
    {
        var resultado = await Handler().Handle(
            new CrearOActualizarPlantillaCredencialCommand([CampoOpcionalCredencial.Foto], null, Guid.NewGuid()), default);

        resultado.Error.Should().Be(PlantillaCredencialErrores.Conflicto);
        _repositorio.Altas.Should().Be(0);
    }

    [Fact]
    public void El_validador_rechaza_un_campo_fuera_de_la_lista_un_texto_largo_y_una_version_vacia()
    {
        var validador = new CrearOActualizarPlantillaCredencialCommandValidator();

        validador.Validate(Comando(null, (CampoOpcionalCredencial)99)).IsValid.Should().BeFalse();
        validador.Validate(Comando(new string('a', 61), CampoOpcionalCredencial.TextoLibre)).IsValid.Should().BeFalse();
        validador.Validate(Comando("   ", CampoOpcionalCredencial.TextoLibre)).IsValid.Should().BeFalse();
        validador.Validate(Comando(null, CampoOpcionalCredencial.TextoLibre)).IsValid.Should().BeFalse();
        validador.Validate(new CrearOActualizarPlantillaCredencialCommand([], null, Guid.Empty)).IsValid.Should().BeFalse();
        validador.Validate(Comando("Casco", CampoOpcionalCredencial.TextoLibre)).IsValid.Should().BeTrue();
    }

    [Fact]
    public void El_validador_mide_el_texto_como_el_dominio_recortado_y_solo_con_su_campo_activo()
    {
        var validador = new CrearOActualizarPlantillaCredencialCommandValidator();
        var sesentaConEspacios = "  " + new string('a', PlantillaCredencial.LongitudMaximaTextoLibre) + "  ";

        validador.Validate(Comando(sesentaConEspacios, CampoOpcionalCredencial.TextoLibre)).IsValid.Should().BeTrue();
        validador.Validate(Comando(new string('a', 70), CampoOpcionalCredencial.Foto)).IsValid.Should()
            .BeTrue("con el texto libre inactivo el texto se descarta");
    }

    [Fact]
    public async Task La_lectura_sin_plantilla_guardada_devuelve_la_de_por_omision()
    {
        var usuario = new Usuario("Consulta", PapelActivo.TenantDeOrigen);
        var handler = new ObtenerPlantillaCredencialQueryHandler(
            new QueryContextFalso([]), new AlcanceDatosServiceFalso(), new AutorizacionInbound(usuario));

        var dto = await handler.Handle(new ObtenerPlantillaCredencialQuery(), default);

        dto.Should().NotBeNull();
        dto!.EsPorOmision.Should().BeTrue();
        dto.Version.Should().BeNull("sin plantilla guardada el comando espera un alta");
        dto.CamposOpcionales.Should().BeEmpty();
        dto.CamposFijos.Should().Equal("NombreTrabajador", "Puesto", "CodigoQr");
    }

    [Fact]
    public async Task La_lectura_devuelve_la_plantilla_guardada()
    {
        var guardada = PlantillaCredencial.Crear(
            [CampoOpcionalCredencial.FechaValidez], null, Guid.NewGuid(), Ahora.UtcDateTime);
        var usuario = new Usuario("GestorCae", PapelActivo.TenantDeOrigen);
        var handler = new ObtenerPlantillaCredencialQueryHandler(
            new QueryContextFalso([guardada]), new AlcanceDatosServiceFalso(), new AutorizacionInbound(usuario));

        var dto = await handler.Handle(new ObtenerPlantillaCredencialQuery(), default);

        dto!.EsPorOmision.Should().BeFalse();
        dto.Version.Should().Be(guardada.Version, "la pantalla la devuelve en el comando");
        dto.CamposOpcionales.Should().Equal(CampoOpcionalCredencial.FechaValidez);
        dto.ActualizadaEnUtc.Should().Be(Ahora.UtcDateTime);
    }

    [Theory]
    [InlineData("ControlAcceso", PapelActivo.TenantDeOrigen, true)]
    [InlineData("Administrador", PapelActivo.Outbound, true)]
    [InlineData("GestorCae", PapelActivo.TenantDeOrigen, false)]
    public async Task La_lectura_es_nula_sin_capacidad_o_fuera_del_lado_de_gestion(string rol, PapelActivo papel, bool ladoDeGestion)
    {
        var usuario = new Usuario(rol, papel);
        var handler = new ObtenerPlantillaCredencialQueryHandler(
            new QueryContextFalso([]), new AlcanceDatosServiceFalso(ladoDeGestion: ladoDeGestion), new AutorizacionInbound(usuario));

        (await handler.Handle(new ObtenerPlantillaCredencialQuery(), default)).Should().BeNull();
    }

    private CambiarColorCarneCommandHandler HandlerColor(
        string rol = "GestorCae", PapelActivo papel = PapelActivo.TenantDeOrigen, bool tenantEntero = true)
    {
        var usuario = new Usuario(rol, papel);
        return new(_repositorio, new AlcanceDatosServiceFalso(tieneAccesoTotal: tenantEntero), usuario, _unidad, _descarte,
            new RelojFijo(Ahora), new AutorizacionInbound(usuario));
    }

    [Theory]
    [InlineData("GestorCae", PapelActivo.TenantDeOrigen)]
    [InlineData("Administrador", PapelActivo.TenantDeOrigen)]
    [InlineData("CoordinadorCae", PapelActivo.Inbound)]
    public async Task Elegir_color_sin_plantilla_la_crea_solo_con_los_campos_fijos(string rol, PapelActivo papel)
    {
        var resultado = await HandlerColor(rol, papel).Handle(new(ColorCarne.Vino, null), default);

        resultado.EsExitoso.Should().BeTrue();
        _repositorio.Altas.Should().Be(1);
        _repositorio.Guardada!.Color.Should().Be(ColorCarne.Vino);
        _repositorio.Guardada.CamposOpcionales.Should().BeEmpty();
        _unidad.Guardados.Should().Be(1);
    }

    [Fact]
    public async Task Cambiar_el_color_conserva_los_campos_y_cambiar_los_campos_conserva_el_color()
    {
        await Handler().Handle(Comando("Casco", CampoOpcionalCredencial.Foto, CampoOpcionalCredencial.TextoLibre), default);

        (await HandlerColor().Handle(new(ColorCarne.Cafe, _repositorio.Guardada!.Version), default)).EsExitoso.Should().BeTrue();

        _repositorio.Altas.Should().Be(1);
        _repositorio.Guardada.CamposOpcionales.Should().Equal(CampoOpcionalCredencial.Foto, CampoOpcionalCredencial.TextoLibre);
        _repositorio.Guardada.TextoLibre.Should().Be("Casco");

        (await Handler().Handle(Edicion(null, CampoOpcionalCredencial.Foto), default)).EsExitoso.Should().BeTrue();

        _repositorio.Guardada.Color.Should().Be(ColorCarne.Cafe);
    }

    [Theory]
    [InlineData("ControlAcceso", PapelActivo.TenantDeOrigen)]
    [InlineData("Consulta", PapelActivo.TenantDeOrigen)]
    [InlineData("Administrador", PapelActivo.Outbound)]
    [InlineData("GestorCae", PapelActivo.Outbound)]
    public async Task Sin_gestion_del_Tenant_TCE_no_se_cambia_el_color(string rol, PapelActivo papel)
    {
        var resultado = await HandlerColor(rol, papel).Handle(new(ColorCarne.Vino, null), default);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _repositorio.Guardada.Should().BeNull();
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Una_cartera_acotada_no_cambia_el_color_del_Tenant_entero()
    {
        var resultado = await HandlerColor(tenantEntero: false).Handle(new(ColorCarne.Vino, null), default);

        resultado.Error.Should().Be(PlantillaCredencialErrores.SinAlcance);
        _repositorio.Guardada.Should().BeNull();
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Un_color_fuera_de_los_seis_se_rechaza_en_el_validador_y_en_el_comando()
    {
        var validador = new CambiarColorCarneCommandValidator();
        validador.Validate(new CambiarColorCarneCommand((ColorCarne)6, null)).IsValid.Should().BeFalse();
        validador.Validate(new CambiarColorCarneCommand(ColorCarne.Azul, Guid.Empty)).IsValid.Should().BeFalse();
        Enum.GetValues<ColorCarne>().Should().HaveCount(6)
            .And.OnlyContain(c => validador.Validate(new CambiarColorCarneCommand(c, null)).IsValid);

        var resultado = await HandlerColor().Handle(new((ColorCarne)6, null), default);

        resultado.Error.Codigo.Should().Be("PlantillaCredencial.Invalida");
        _repositorio.Guardada.Should().BeNull();
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Elegir_color_sobre_un_diseno_que_ya_no_es_el_guardado_es_conflicto_y_no_pisa()
    {
        await HandlerColor().Handle(new(ColorCarne.Pizarra, null), default);

        (await HandlerColor().Handle(new(ColorCarne.Vino, null), default)).Error.Should().Be(PlantillaCredencialErrores.Conflicto);
        (await HandlerColor().Handle(new(ColorCarne.Vino, Guid.NewGuid()), default)).Error.Codigo
            .Should().Be(ConcurrenciaOptimista.CodigoConflicto);

        _repositorio.Guardada!.Color.Should().Be(ColorCarne.Pizarra);
        _unidad.Guardados.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dos_personas_que_eligen_color_a_la_vez_reciben_conflicto(bool primeraVez)
    {
        if (!primeraVez)
            await HandlerColor().Handle(new(ColorCarne.Pizarra, null), default);
        _unidad.ExcepcionAlGuardar = primeraVez
            ? new DbUpdateException("duplicada", new ErrorDeBase("23505"))
            : new DbUpdateConcurrencyException("otra edición");

        var resultado = await HandlerColor().Handle(new(ColorCarne.Vino, _repositorio.Guardada?.Version), default);

        resultado.Error.Should().Be(PlantillaCredencialErrores.Conflicto);
        _descarte.Descartes.Should().Be(1);
    }

    [Fact]
    public async Task La_lectura_devuelve_el_color_guardado_y_azul_sin_plantilla()
    {
        var guardada = PlantillaCredencial.Crear([], null, Guid.NewGuid(), Ahora.UtcDateTime);
        guardada.CambiarColor(ColorCarne.Petroleo, Guid.NewGuid(), Ahora.UtcDateTime);

        foreach (var (plantillas, esperado) in new (List<PlantillaCredencial>, ColorCarne)[]
                 { ([guardada], ColorCarne.Petroleo), ([], ColorCarne.Azul) })
        {
            var handler = new ObtenerPlantillaCredencialQueryHandler(new QueryContextFalso(plantillas), new AlcanceDatosServiceFalso(),
                new AutorizacionInbound(new Usuario("GestorCae", PapelActivo.TenantDeOrigen)));

            (await handler.Handle(new ObtenerPlantillaCredencialQuery(), default))!.Color.Should().Be(esperado);
        }
    }

    private sealed class Usuario(string? rol, PapelActivo papel) : ICurrentUserService
    {
        private readonly Guid _id = Guid.NewGuid();

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(_id);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private sealed class RepositorioFalso : IPlantillaCredencialRepository
    {
        public PlantillaCredencial? Guardada { get; private set; }
        public int Altas { get; private set; }

        public Task<PlantillaCredencial?> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult(Guardada);

        public void Agregar(PlantillaCredencial plantilla)
        {
            Guardada = plantilla;
            Altas++;
        }
    }

    private sealed class QueryContextFalso(List<PlantillaCredencial> plantillas) : IPlantillaCredencialQueryContext
    {
        public IQueryable<PlantillaCredencial> PlantillasCredencial =>
            new TestAsyncQueryable<PlantillaCredencial>(plantillas.AsQueryable());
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

using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Web.Services;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// De dónde saca <see cref="LectorHuellaDeAlcance"/> cada dato y en qué orden. Que la autorización de la selección sea
/// correcta lo prueban, contra la base, las de <c>RevalidacionClienteActivoMiddleware</c>: aquí solo que se llama.
/// </summary>
public class LectorHuellaDeAlcanceTests
{
    private readonly Circuito _circuito = new();

    private LectorHuellaDeAlcance Lector(PuertaAccesoDatos? puerta = null) => new(
        puerta ?? new PuertaAccesoDatos(), _circuito, _circuito, [_circuito], _circuito, _circuito, _circuito,
        tenants: null!, operaciones: null!, _circuito, _circuito);

    [Fact]
    public async Task Al_revalidar_descarta_lo_memoizado_antes_de_leer_y_la_inicial_no_descarta_nada()
    {
        await Lector().LeerAsync(descartarMemoria: false);
        _circuito.Pasos.Should().NotContain("invalidar");
        _circuito.Pasos.Clear();

        await Lector().LeerAsync(descartarMemoria: true);
        _circuito.Pasos.Should().StartWith(["invalidar", "invalidar"], "el alcance y los demás memos, antes de leer nada")
            .And.Contain("acceso total");
    }

    [Fact]
    public async Task Espera_a_la_lectura_en_vuelo_del_circuito_antes_de_descartar()
    {
        var puerta = new PuertaAccesoDatos();
        var enVuelo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lecturaAnterior = puerta.EjecutarAsync(async () =>
        {
            await enVuelo.Task;
            _circuito.Pasos.Add("lectura anterior");
            return 0;
        }, CancellationToken.None);

        var huella = Lector(puerta).LeerAsync(descartarMemoria: true);
        _circuito.Pasos.Should().BeEmpty();
        enVuelo.SetResult();
        await Task.WhenAll(lecturaAnterior, huella);

        _circuito.Pasos.Should().StartWith(["lectura anterior", "invalidar"],
            "una lectura que acabara después volvería a memoizar el alcance anterior");
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task La_cobertura_distingue_sin_recorte_Tenant_entero_y_conjunto(bool sinRecorte, bool tenantEntero, bool sinConjunto)
    {
        (_circuito.SinRecorte, _circuito.TenantEntero) = (sinRecorte, tenantEntero);

        var huella = await Lector().LeerAsync(descartarMemoria: true);

        (huella.SinRecorte, huella.TenantEntero).Should().Be((sinRecorte, tenantEntero));
        huella.Clientes.Should().BeEquivalentTo(sinConjunto ? [] : _circuito.Clientes);
    }

    [Theory]
    [InlineData(PapelActivo.Inbound, true)]
    [InlineData(PapelActivo.Outbound, false)]
    public async Task El_alcance_se_lee_en_el_ambito_del_papel_activo(PapelActivo papel, bool ambitoInbound)
    {
        _circuito.Papel = papel;
        _circuito.OutboundCerrado = true;

        var huella = await Lector().LeerAsync(descartarMemoria: true);

        huella.Papel.Should().Be(papel);
        huella.OutboundCerrado.Should().BeTrue();
        _circuito.AmbitosAlLeer.Should().NotBeEmpty().And.OnlyContain(a => a == ambitoInbound);
        AmbitoPeticionInbound.Activo.Should().BeFalse("el ámbito se cierra al terminar");
    }

    [Fact]
    public async Task Con_Sesion_Privilegiada_la_autorizacion_se_revalida_contra_la_base_y_no_con_la_memoria()
    {
        (_circuito.TenantIdSeleccionado, _circuito.SesionPrivilegiadaIdSeleccionada) = (Guid.NewGuid(), Guid.NewGuid());

        var huella = await Lector().LeerAsync(descartarMemoria: true);

        huella.Autorizada.Should().BeFalse("la sesión ya no revalida");
        _circuito.Pasos.Should().Contain("revalidar sesión");
        (huella.Tenant, huella.SesionPrivilegiada).Should().Be(
            (_circuito.TenantIdSeleccionado, _circuito.SesionPrivilegiadaIdSeleccionada));
    }

    [Fact]
    public async Task Una_seleccion_denegada_termina_la_lectura_aunque_lo_demas_fuera_a_fallar()
    {
        (_circuito.TenantIdSeleccionado, _circuito.SesionPrivilegiadaIdSeleccionada) = (Guid.NewGuid(), Guid.NewGuid());
        _circuito.FalloAlLeerElPapel = new InvalidOperationException("sin conexión");

        var huella = await Lector().LeerAsync(descartarMemoria: true);

        huella.Autorizada.Should().BeFalse("un fallo posterior no puede convertir la denegación en «no se ha podido calcular»");
        _circuito.Pasos.Should().NotContain("acceso total");
    }

    [Theory]
    [InlineData(1, SituacionDeRelectura.AlDia)]
    [InlineData(2, SituacionDeRelectura.Bloqueado)]
    public async Task Un_fallo_al_comprobar_la_seleccion_se_repite_una_vez_y_despues_oculta_la_pagina(
        int fallos, SituacionDeRelectura situacion)
    {
        (_circuito.TenantIdSeleccionado, _circuito.SesionPrivilegiadaIdSeleccionada) = (Guid.NewGuid(), Guid.NewGuid());
        _circuito.SesionVigente = true;
        var coordinador = await CoordinadorAsync();

        _circuito.FallosAlRevalidarLaSesion = fallos;
        coordinador.AnotarAviso();
        var releido = await coordinador.ReleerAsync(() => Task.CompletedTask);

        _circuito.Pasos.Count(p => p == "revalidar sesión").Should().Be(3, "una al abrir y dos por el aviso");
        releido.Should().Be(fallos == 1);
        coordinador.Situacion.Should().Be(situacion);
    }

    [Fact]
    public async Task Con_el_circuito_cerrandose_el_fallo_de_la_seleccion_ni_se_repite_ni_se_convierte_en_bloqueo()
    {
        (_circuito.TenantIdSeleccionado, _circuito.SesionPrivilegiadaIdSeleccionada) = (Guid.NewGuid(), Guid.NewGuid());
        var puerta = new PuertaAccesoDatos();
        _circuito.FallosAlRevalidarLaSesion = 2;
        _circuito.AlFallar = () => _ = puerta.CerrarAsync(TimeSpan.FromSeconds(1));

        var leer = () => Lector(puerta).LeerAsync(descartarMemoria: true);

        await leer.Should().ThrowExactlyAsync<InvalidOperationException>();
        _circuito.Pasos.Count(p => p == "revalidar sesión").Should().Be(1, "un circuito que se cierra no vuelve a la base");
    }

    [Fact]
    public async Task Un_fallo_posterior_a_comprobar_la_seleccion_no_oculta_la_pagina()
    {
        (_circuito.TenantIdSeleccionado, _circuito.SesionPrivilegiadaIdSeleccionada) = (Guid.NewGuid(), Guid.NewGuid());
        _circuito.SesionVigente = true;
        var coordinador = await CoordinadorAsync();

        _circuito.FalloAlLeerElPapel = new InvalidOperationException("sin conexión");
        coordinador.AnotarAviso();
        await coordinador.ReleerAsync(() => Task.CompletedTask);

        coordinador.Situacion.Should().Be(SituacionDeRelectura.SinCargar);
    }

    private async Task<CoordinadorDeRelectura> CoordinadorAsync()
    {
        var puerta = new PuertaAccesoDatos();
        var coordinador = new CoordinadorDeRelectura(Lector(puerta), puerta, new SinTenant(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CoordinadorDeRelectura>.Instance);
        await coordinador.GuardarHuellaInicialAsync();
        return coordinador;
    }

    private sealed class SinTenant : ITenantActual
    {
        public Guid? TenantId => null;
    }

    [Fact]
    public async Task La_huella_dice_de_quien_es()
    {
        var huella = await Lector().LeerAsync(descartarMemoria: true);

        (huella.Usuario, huella.TenantDeOrigen, huella.Rol).Should().Be((_circuito.Usuario, _circuito.TenantDeOrigen, "Consulta"));
    }

    private sealed class Circuito : IAlcanceDatosService, IInvalidadorAlcance, IMemoPorContexto, IClienteActivoSeleccionado,
        ICurrentUserService, ICriterioDeOutbound, ISesionPrivilegiadaActual, ILectorCoberturaInbound
    {
        public List<string> Pasos { get; } = [];
        public List<bool> AmbitosAlLeer { get; } = [];
        public bool SinRecorte { get; set; }
        public bool TenantEntero { get; set; }
        public IReadOnlyList<Guid> Clientes { get; } = [Guid.NewGuid(), Guid.NewGuid()];
        public PapelActivo Papel { get; set; } = PapelActivo.Outbound;
        public bool OutboundCerrado { get; set; }
        public Exception? FalloAlLeerElPapel { get; set; }
        public bool SesionVigente { get; set; }
        public int FallosAlRevalidarLaSesion { get; set; }
        public Action? AlFallar { get; set; }
        public Guid Usuario { get; } = Guid.NewGuid();
        public Guid TenantDeOrigen { get; } = Guid.NewGuid();
        public Guid? TenantIdSeleccionado { get; set; }
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada { get; set; }

        private Task<T> Leer<T>(string paso, T valor)
        {
            Pasos.Add(paso);
            AmbitosAlLeer.Add(AmbitoPeticionInbound.Activo);
            return Task.FromResult(valor);
        }

        void IInvalidadorAlcance.Invalidar() => Pasos.Add("invalidar");
        void IMemoPorContexto.Invalidar() => Pasos.Add("invalidar");

        public Task<bool> TieneAccesoTotalAsync(CancellationToken cancellationToken = default) => Leer("acceso total", SinRecorte);
        public Task<bool> AlcanzaElTenantEnteroAsync(CancellationToken cancellationToken = default) => Leer("Tenant entero", TenantEntero);
        public Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
            Leer<IReadOnlyList<Guid>?>("conjunto", Clientes);

        public Task<PapelActivo> ObtenerPapelActivoAsync() =>
            FalloAlLeerElPapel is { } fallo ? Task.FromException<PapelActivo>(fallo) : Task.FromResult(Papel);
        public Task<bool> AdmiteOutboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) => Task.FromResult(!OutboundCerrado);
        public Task<bool> CierraPorSoloInboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) => Task.FromResult(OutboundCerrado);

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("la memoria de la sesión no sirve para revalidar");

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default)
        {
            Pasos.Add("revalidar sesión");
            if (FallosAlRevalidarLaSesion-- > 0)
            {
                AlFallar?.Invoke();
                throw new InvalidOperationException("sin conexión");
            }

            return Task.FromResult(SesionVigente ? default(SesionPrivilegiadaActiva) : (SesionPrivilegiadaActiva?)null);
        }

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Usuario);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(null);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("Consulta");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(TenantDeOrigen);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);

        /// <summary>Como el pipeline: el ámbito de Inbound solo está abierto mientras dura la petición.</summary>
        async Task<CoberturaDeAlcance> ILectorCoberturaInbound.LeerAsync(CancellationToken cancellationToken)
        {
            using (AmbitoPeticionInbound.Abrir())
                return await CoberturaDeAlcance.LeerAsync(this, cancellationToken);
        }

        private static Task<T> NoSePide<T>() => throw new NotSupportedException();
        public Task<bool> OperaDesdeElLadoDeGestionAsync(CancellationToken cancellationToken = default) => NoSePide<bool>();

        public Task<IReadOnlyCollection<Guid>> ObtenerDocumentoIdsHechosParaOtroClienteAsync(CancellationToken cancellationToken = default) =>
            NoSePide<IReadOnlyCollection<Guid>>();
        public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default) => NoSePide<IReadOnlyList<Guid>?>();
        public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsParaGestionAsync(CancellationToken cancellationToken = default) => NoSePide<IReadOnlyList<Guid>?>();
        public Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsVisiblesAsync(CancellationToken cancellationToken = default) => NoSePide<IReadOnlyList<Guid>?>();
        public Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsParaGestionAsync(CancellationToken cancellationToken = default) => NoSePide<IReadOnlyList<Guid>?>();
        public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsVisiblesAsync(CancellationToken cancellationToken = default) => NoSePide<IReadOnlyList<Guid>?>();
        public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsParaGestionAsync(CancellationToken cancellationToken = default) => NoSePide<IReadOnlyList<Guid>?>();
        public Task<bool> SubcontrataEliminadaParaGestionVisibleAsync(Guid subcontrataId, CancellationToken cancellationToken = default) => NoSePide<bool>();
        public Task<bool> VehiculoEliminadoVisibleAsync(Guid? empresaId, Guid? empresaSubcontratistaId, CancellationToken cancellationToken = default) => NoSePide<bool>();
        public Task<IReadOnlyList<Guid>?> ObtenerTrabajadorIdsVisiblesAsync(CancellationToken cancellationToken = default) => NoSePide<IReadOnlyList<Guid>?>();
        public Task<IReadOnlyList<Guid>?> ObtenerVehiculoIdsVisiblesAsync(CancellationToken cancellationToken = default) => NoSePide<IReadOnlyList<Guid>?>();
        public Task<bool> ConexionIntegracionVisibleAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default) => NoSePide<bool>();
    }
}

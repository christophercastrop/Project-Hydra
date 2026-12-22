using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// El orden de <see cref="LecturaConVisibilidad"/>: descartar, revalidar, leer y volver a descartar, todo dentro de la
/// instantánea estricta y en cada intento. La instantánea de verdad y las memorias reales sobre PostgreSQL las prueba
/// <c>QueHayQueHacerBajoRlsTests</c>.
/// </summary>
public class LecturaConVisibilidadTests
{
    private const string Alcance = "descartar alcance";
    private const string Memo = "descartar memo";
    private const string Revalidar = "revalidar";
    private const string Leer = "leer";
    private const string SinAcceso = "sin acceso";

    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();
    private readonly List<string> _pasos = [];
    private readonly SesionDePrueba _sesion;

    public LecturaConVisibilidadTests() => _sesion = new SesionDePrueba(() => Anotar(Revalidar));

    /// <summary>Fuera de la instantánea el paso queda marcado, así que ninguna secuencia esperada coincide.</summary>
    private void Anotar(string paso) => _pasos.Add(_comunicaciones.DentroDeInstantanea ? paso : $"{paso} FUERA");

    private LecturaConVisibilidad Pieza(params IMemoPorContexto[] otras) => new(
        _comunicaciones, new Invalidador(() => Anotar(Alcance)), [new MemoFalsa(() => Anotar(Memo)), .. otras], _sesion, _sesion);

    private Task<string> LeerAsync(CancellationToken cancellationToken)
    {
        Anotar(Leer);
        return Task.FromResult("leído");
    }

    [Fact]
    public async Task Sin_Sesion_Privilegiada_descarta_lee_y_vuelve_a_descartar_sin_revalidar()
    {
        (await Pieza().EjecutarAsync(LeerAsync, SinAcceso, CancellationToken.None)).Should().Be("leído");

        _pasos.Should().Equal(Alcance, Memo, Leer, Alcance, Memo);
        _comunicaciones.InstantaneasAbiertas.Should().Be(1);
    }

    [Fact]
    public async Task Con_una_Sesion_Privilegiada_que_resuelve_la_revalida_despues_de_descartar_y_antes_de_leer()
    {
        _sesion.HaySeleccionada = true;

        (await Pieza().EjecutarAsync(LeerAsync, SinAcceso, CancellationToken.None)).Should().Be("leído");

        _pasos.Should().Equal(Alcance, Memo, Revalidar, Leer, Alcance, Memo);
    }

    [Fact]
    public async Task Con_una_Sesion_Privilegiada_que_ya_no_resuelve_no_lee_y_devuelve_el_valor_sin_acceso()
    {
        _sesion.HaySeleccionada = true;
        _sesion.Vigente = _ => false;

        (await Pieza().EjecutarAsync(LeerAsync, SinAcceso, CancellationToken.None)).Should().Be(SinAcceso);

        _pasos.Should().Equal(Alcance, Memo, Revalidar, Alcance, Memo);
    }

    [Fact]
    public async Task Cada_intento_repite_la_secuencia_entera_y_decide_con_su_propia_revalidacion()
    {
        _comunicaciones.IntentosDeLaInstantaneaEstricta = 2;
        _sesion.HaySeleccionada = true;
        _sesion.Vigente = revalidacion => revalidacion == 1;

        (await Pieza().EjecutarAsync(LeerAsync, SinAcceso, CancellationToken.None))
            .Should().Be(SinAcceso, "la sesión se revocó entre el primer intento y su repetición");

        _pasos.Should().Equal(
            Alcance, Memo, Revalidar, Leer, Alcance, Memo,
            Alcance, Memo, Revalidar, Alcance, Memo);
    }

    [Fact]
    public async Task Una_excepcion_de_la_lectura_se_propaga_con_las_memorias_descartadas()
    {
        var ejecutar = () => Pieza().EjecutarAsync<string>(_ =>
        {
            Anotar(Leer);
            throw new InvalidOperationException("falla la lectura");
        }, SinAcceso, CancellationToken.None);

        await ejecutar.Should().ThrowAsync<InvalidOperationException>().WithMessage("falla la lectura");
        _pasos.Should().Equal(Alcance, Memo, Leer, Alcance, Memo);
    }

    [Fact]
    public async Task Una_excepcion_al_revalidar_no_lee_y_deja_las_memorias_descartadas()
    {
        _sesion.HaySeleccionada = true;
        _sesion.Vigente = _ => throw new InvalidOperationException("falla la revalidación");

        var ejecutar = () => Pieza().EjecutarAsync(LeerAsync, SinAcceso, CancellationToken.None);

        await ejecutar.Should().ThrowAsync<InvalidOperationException>().WithMessage("falla la revalidación");
        _pasos.Should().Equal(Alcance, Memo, Revalidar, Alcance, Memo);
    }

    [Fact]
    public async Task Una_cancelacion_a_mitad_de_la_lectura_se_propaga_con_las_memorias_descartadas()
    {
        using var cancelacion = new CancellationTokenSource();

        var ejecutar = () => Pieza().EjecutarAsync(async dentro =>
        {
            Anotar(Leer);
            await cancelacion.CancelAsync();
            dentro.ThrowIfCancellationRequested();
            return "leído";
        }, SinAcceso, cancelacion.Token);

        await ejecutar.Should().ThrowAsync<OperationCanceledException>();
        _pasos.Should().Equal(Alcance, Memo, Leer, Alcance, Memo);
    }

    [Fact]
    public async Task Una_memoria_de_presentacion_no_se_descarta()
    {
        var presentacion = new MemoDePresentacionFalsa();

        await Pieza(presentacion).EjecutarAsync(LeerAsync, SinAcceso, CancellationToken.None);

        presentacion.Descartes.Should().Be(0);
        _pasos.Should().Equal([Alcance, Memo, Leer, Alcance, Memo], "control: la que no lleva la marca sí se descarta");
    }

    /// <summary>
    /// Con el <see cref="CriterioDeOutbound"/> real y su memo de 60 segundos: ni lo memoizado antes decide dentro, ni lo
    /// calculado dentro de la instantánea decide después.
    /// </summary>
    [Fact]
    public async Task El_criterio_de_Outbound_no_entra_ni_sale_memoizado_de_la_lectura()
    {
        var soloInbound = new SoloInboundVariable();
        await using var servicios = new ServiceCollection()
            .AddSingleton<ITenantActual>(new TenantFijo())
            .AddSingleton<ITenantSoloInbound>(soloInbound)
            .BuildServiceProvider();
        var criterio = new CriterioDeOutbound(servicios);
        Task<bool> CierraAsync(CancellationToken ct = default) =>
            criterio.CierraPorSoloInboundAsync(PapelActivo.TenantDeOrigen, ct);
        (await CierraAsync()).Should().BeFalse();

        soloInbound.Valor = true;
        (await CierraAsync()).Should().BeFalse("control: la memo sigue contestando lo anterior");
        var dentro = await Pieza(criterio).EjecutarAsync(async ct =>
        {
            var cierra = await CierraAsync(ct);
            soloInbound.Valor = false;
            (await CierraAsync(ct)).Should().BeTrue("control: dentro de la lectura la memo sirve la misma respuesta");
            return cierra;
        }, false, CancellationToken.None);

        dentro.Should().BeTrue("se descartó lo memoizado antes de abrir la instantánea");
        (await CierraAsync()).Should().BeFalse("y lo calculado dentro no queda para la consulta siguiente");
    }

    [Fact]
    public void Con_AddApplication_es_Scoped_como_las_memorias_que_descarta()
    {
        var servicios = new ServiceCollection();
        servicios.AddApplication();

        servicios.Single(d => d.ServiceType == typeof(LecturaConVisibilidad)).Lifetime.Should().Be(ServiceLifetime.Scoped);
    }

    private sealed class Invalidador(Action alDescartar) : IInvalidadorAlcance
    {
        public void Invalidar() => alDescartar();
    }

    private sealed class MemoFalsa(Action alDescartar) : IMemoPorContexto
    {
        public void Invalidar() => alDescartar();
    }

    private sealed class MemoDePresentacionFalsa : IMemoDePresentacion
    {
        public int Descartes { get; private set; }
        public void Invalidar() => Descartes++;
    }

    private sealed class SoloInboundVariable : ITenantSoloInbound
    {
        public bool Valor { get; set; }
        public Task<bool> EsSoloInboundAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(Valor);
    }

    private sealed class TenantFijo : ITenantActual
    {
        public Guid? TenantId { get; } = Guid.NewGuid();
    }

    /// <summary>La memo falla: la pieza no puede decidir con ella.</summary>
    private sealed class SesionDePrueba(Action alRevalidar) : ISesionPrivilegiadaActual, ICoordenadaSesionPrivilegiada
    {
        private int _revalidaciones;

        public bool HaySeleccionada { get; set; }

        /// <summary>Si la sesión resuelve en la revalidación número n (la primera es la 1).</summary>
        public Func<int, bool> Vigente { get; set; } = _ => true;

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("La memo de la Sesión Privilegiada no decide esta lectura.");

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default)
        {
            alRevalidar();
            return Task.FromResult<SesionPrivilegiadaActiva?>(Vigente(++_revalidaciones)
                ? new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CapacidadPrivilegio.SoporteLectura, null)
                : null);
        }
    }
}

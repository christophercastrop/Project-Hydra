using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// El orden de <see cref="EscrituraConVisibilidad"/>: retener el acceso, descartar lo memoizado, comprobar, escribir y volver a
/// descartar, dentro de la transacción. Que la retirada y la escritura se esperen lo prueba
/// <c>EscrituraConVisibilidadBajoRlsTests</c> con PostgreSQL.
/// </summary>
public class EscrituraConVisibilidadTests
{
    private const string Retener = "retener";
    private const string Descartar = "descartar";
    private const string Comprobar = "comprobar";
    private const string Escribir = "escribir";

    private static readonly Error NoEncontrada = Error.Crear("Conversacion.NoEncontrada", "No encontramos esta conversación.");

    private readonly List<string> _pasos = [];
    private readonly ConversacionRepositorioFalso _conversaciones = new();
    private readonly TransaccionDeComandoFalsa _transaccion = new();
    private readonly DescarteCambiosPendientesFalso _descarte = new();
    private readonly Conversacion _hilo = new("Documentación", Guid.NewGuid());
    private Result<EquipoBloqueado> _bloqueo = new EquipoBloqueado(null, new HashSet<Guid>());
    private Func<bool> _cierraPorSoloInbound = () => false;

    public EscrituraConVisibilidadTests()
    {
        _conversaciones.Conversaciones.Add(_hilo);
        _conversaciones.AlLeerAncla = _ => _pasos.Add(Comprobar);
    }

    private EscrituraConVisibilidad Pieza(IAlcanceDatosService? alcance = null, ITransaccionDeComando? transaccion = null) => new(
        transaccion ?? _transaccion, new Bloqueo(this),
        MemoriasDePrueba.Crear(new Invalidador(() => _pasos.Add(Descartar)), cierraPorSoloInbound: () => _cierraPorSoloInbound()),
        alcance ?? new AlcanceDatosServiceFalso(), _conversaciones, _descarte);

    private Task<Result> EjecutarAsync(EscrituraConVisibilidad pieza, Func<Result>? escribir = null, params Guid[] ids) =>
        pieza.EjecutarAsync(ids.Length == 0 ? [_hilo.Id] : ids, NoEncontrada, (_, _) =>
        {
            _pasos.Add(Escribir);
            return Task.FromResult(escribir?.Invoke() ?? Result.Exito());
        }, CancellationToken.None);

    [Fact]
    public async Task Retiene_el_acceso_antes_de_descartar_y_comprueba_despues()
    {
        (await EjecutarAsync(Pieza())).EsExitoso.Should().BeTrue();

        _pasos.Distinct().Should().Equal(Retener, Descartar, Comprobar, Escribir);
        _pasos.Last().Should().Be(Descartar);
        _transaccion.Confirmadas.Should().Be(1);
    }

    /// <summary>La otra ejecución repetiría la escritura si se pierde la respuesta del COMMIT.</summary>
    [Fact]
    public async Task Pide_la_ejecucion_que_recupera_una_confirmacion_perdida()
    {
        var transaccion = new SoloConRecuperacion();

        (await EjecutarAsync(Pieza(transaccion: transaccion))).EsExitoso.Should().BeTrue();

        transaccion.Ejecutadas.Should().Be(1);
    }

    [Fact]
    public async Task Con_la_espera_agotada_no_lee_ni_escribe()
    {
        _bloqueo = Result.Fallo<EquipoBloqueado>(BloqueoAccesoEfectivoErrores.EsperaAgotada);

        (await EjecutarAsync(Pieza())).Error.Should().Be(BloqueoAccesoEfectivoErrores.EsperaAgotada);

        _pasos.Should().Equal(Retener);
        _transaccion.Deshechas.Should().Be(1);
    }

    [Fact]
    public async Task Con_cambios_del_circuito_sin_guardar_no_abre_la_transaccion()
    {
        _conversaciones.ConCambiosPendientes.Add(Guid.NewGuid());

        (await EjecutarAsync(Pieza())).Error.Codigo.Should().Be("Conversacion.CambiosSinGuardar");

        _transaccion.Ejecutadas.Should().Be(0);
        _pasos.Should().BeEmpty();
    }

    [Fact]
    public async Task Basta_una_conversacion_fuera_de_alcance_para_no_escribir()
    {
        var ajena = new Conversacion("De otro", Guid.NewGuid());
        _conversaciones.Conversaciones.Add(ajena);
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_hilo.ClienteId!.Value]);

        (await EjecutarAsync(Pieza(alcance), null, _hilo.Id, ajena.Id)).Error.Should().Be(NoEncontrada);

        _pasos.Should().NotContain(Escribir);
        _pasos.Last().Should().Be(Descartar);
    }

    [Fact]
    public async Task La_escritura_recibe_cada_conversacion_una_vez_y_en_orden_de_Id()
    {
        var otra = new Conversacion("Otra", Guid.NewGuid());
        _conversaciones.Conversaciones.Add(otra);
        IReadOnlyList<Conversacion> recibidas = [];

        await Pieza().EjecutarAsync([otra.Id, _hilo.Id, otra.Id], NoEncontrada, (cargadas, _) =>
        {
            recibidas = cargadas;
            return Task.FromResult(Result.Exito());
        }, CancellationToken.None);

        recibidas.Select(c => c.Id).Should().Equal(new[] { _hilo.Id, otra.Id }.Order());
    }

    /// <summary>Sin ninguna conversación no hay acceso que comprobar: no se escribe.</summary>
    [Fact]
    public async Task Sin_ninguna_conversacion_no_abre_la_transaccion()
    {
        var ejecutar = () => Pieza().EjecutarAsync([], NoEncontrada, (_, _) =>
        {
            _pasos.Add(Escribir);
            return Task.FromResult(Result.Exito());
        }, CancellationToken.None);

        await ejecutar.Should().ThrowAsync<ArgumentException>();
        _transaccion.Ejecutadas.Should().Be(0);
        _pasos.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_de_la_escritura_deshace_la_transaccion_y_descarta_lo_pendiente()
    {
        var error = Error.Crear("Prueba.Fallo", "No se puede.");

        (await EjecutarAsync(Pieza(), () => Result.Fallo(error))).Error.Should().Be(error);

        _transaccion.Deshechas.Should().Be(1);
        _descarte.VecesDescartado.Should().Be(1);
    }

    [Fact]
    public async Task Una_escritura_con_exito_no_descarta_lo_pendiente()
    {
        (await EjecutarAsync(Pieza())).EsExitoso.Should().BeTrue();

        _descarte.VecesDescartado.Should().Be(0);
    }

    public static TheoryData<Exception> Excepciones =>
        new([new DbUpdateException("falla"), new OperationCanceledException(), new InvalidOperationException("falla")]);

    [Theory]
    [MemberData(nameof(Excepciones), DisableDiscoveryEnumeration = true)]
    public async Task Si_la_escritura_lanza_descarta_lo_pendiente_y_las_memorias_y_propaga(Exception excepcion)
    {
        var ejecutar = () => EjecutarAsync(Pieza(), () => throw excepcion);

        (await ejecutar.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(excepcion);
        _descarte.VecesDescartado.Should().Be(1);
        _pasos.Last().Should().Be(Descartar);
    }

    [Fact]
    public async Task El_marco_de_solo_Inbound_y_el_equipo_retenido_rigen_solo_mientras_se_escribe()
    {
        var empresa = new Conversacion("De una Empresa", empresaId: Guid.NewGuid());
        _conversaciones.Conversaciones.Add(empresa);
        _cierraPorSoloInbound = () => true;
        bool? acotada = null;
        EquipoBloqueado? equipo = null;

        (await EjecutarAsync(Pieza(), () =>
        {
            (acotada, equipo) = (AmbitoComunicacionesSoloInbound.Activo, AmbitoEquipoBloqueado.Actual);
            return Result.Exito();
        }, empresa.Id)).EsExitoso.Should().BeTrue();

        acotada.Should().BeTrue();
        equipo.Should().BeSameAs(_bloqueo.Valor);
        AmbitoComunicacionesSoloInbound.Activo.Should().BeFalse();
        AmbitoEquipoBloqueado.Actual.Should().BeNull();
    }

    /// <summary>Quien se incorporó después de retener podría darle acceso: no se afirma que la conversación no exista.</summary>
    [Fact]
    public async Task Sin_acceso_y_con_el_equipo_recien_cambiado_pide_reintentar()
    {
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: []);
        (await EjecutarAsync(Pieza(alcance))).Error.Should().Be(NoEncontrada, "control: con el equipo retenido entero");

        _bloqueo.Valor.Acotar([Guid.NewGuid()]);

        (await EjecutarAsync(Pieza(alcance))).Error.Should().Be(BloqueoAccesoEfectivoErrores.CambioDeEquipo);
    }

    [Fact]
    public void El_marco_del_equipo_restaura_el_anterior_y_no_sobrevive_a_su_cierre()
    {
        var exterior = new EquipoBloqueado(null, new HashSet<Guid>());
        var interior = new EquipoBloqueado(null, new HashSet<Guid>());

        using (AmbitoEquipoBloqueado.Fijar(exterior))
        {
            using (AmbitoEquipoBloqueado.Fijar(interior))
                AmbitoEquipoBloqueado.Actual.Should().BeSameAs(interior);
            AmbitoEquipoBloqueado.Actual.Should().BeSameAs(exterior);
        }

        AmbitoEquipoBloqueado.Actual.Should().BeNull();
    }

    private sealed class SoloConRecuperacion : ITransaccionDeComando
    {
        public int Ejecutadas { get; private set; }

        public Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Sin recuperación.");

        public Task<Result> EjecutarConRecuperacionAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            Ejecutadas++;
            return operacion(cancellationToken);
        }
    }

    private sealed class Bloqueo(EscrituraConVisibilidadTests prueba) : IBloqueoAccesoEfectivo
    {
        public Task<Result<EquipoBloqueado>> BloquearAsync(CancellationToken cancellationToken = default)
        {
            prueba._pasos.Add(Retener);
            return Task.FromResult(prueba._bloqueo);
        }

        public Task<Result<EquipoBloqueado>> BloquearCuentaAsync(
            Guid usuarioId, Guid tenantOrigenId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Se retiene el acceso de quien escribe.");
    }

    private sealed class Invalidador(Action alDescartar) : IInvalidadorAlcance
    {
        public void Invalidar() => alDescartar();
    }
}
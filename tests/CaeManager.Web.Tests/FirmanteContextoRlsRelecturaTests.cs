using CaeManager.Infrastructure.Persistence.ContextoRls;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CaeManager.Web.Tests;

/// <summary>
/// Con qué clave firma <see cref="FirmanteContextoRls"/> cuando falla la relectura periódica: la anterior mientras cubra
/// un token entero, y ninguna si caduca antes, si la base respondió que no hay clave o si se invalidó. La lectura es
/// simulada y la conexión no se abre; que la base acepte o rechace el token lo prueba <c>ContextoRlsFirmadoTests</c>.
/// </summary>
public sealed class FirmanteContextoRlsRelecturaTests : IDisposable
{
    private const string Correo = "persona@ejemplo.test";
    private static readonly TimeSpan Ttl = FirmanteContextoRls.TtlPorDefecto;
    private static readonly TimeSpan Rotacion = FirmanteContextoRls.RotacionPorDefecto;
    private static readonly TimeSpan Espera = TimeSpan.FromSeconds(30);

    private readonly RelojManual _reloj = new();
    private readonly RegistroQueCapturaTodo<FirmanteContextoRls> _registro = new();
    private readonly NpgsqlConnection _conexion = new("Host=localhost;Database=base-de-prueba");
    private Func<Task<ClaveContextoLeida?>> _lectura = Falla;
    private int _lecturas;

    public void Dispose() => _conexion.Dispose();

    [Fact]
    public async Task Con_la_clave_vigente_una_relectura_fallida_sigue_firmando_y_reintenta_tras_la_espera()
    {
        var anterior = Clave(ClaveContextoRls.VigenciaPorDefecto);
        var nueva = Clave(ClaveContextoRls.VigenciaPorDefecto);
        var firmante = await FirmanteConClaveAsync(anterior);

        _reloj.Avanzar(Rotacion);
        _lectura = Falla;
        (await ClaveDeFirmaAsync(firmante)).Should().BeSameAs(anterior, "la relectura falló, pero la clave sigue vigente");
        _lecturas.Should().Be(2, "control: sí se intentó releer");

        _reloj.Avanzar(Espera - TimeSpan.FromSeconds(1));
        (await ClaveDeFirmaAsync(firmante)).Should().BeSameAs(anterior);
        _lecturas.Should().Be(2, "durante la espera no se reintenta en cada comando");

        _reloj.Avanzar(TimeSpan.FromSeconds(1));
        _lectura = () => Task.FromResult<ClaveContextoLeida?>(nueva);
        (await ClaveDeFirmaAsync(firmante)).Should().BeSameAs(nueva, "pasada la espera se reintenta y se recoge la nueva");
        _lecturas.Should().Be(3);
    }

    [Fact]
    public async Task Firmar_con_la_clave_anterior_tras_un_fallo_queda_registrado_como_error()
    {
        var firmante = await FirmanteConClaveAsync(Clave(ClaveContextoRls.VigenciaPorDefecto));
        _registro.Entradas.Should().BeEmpty("control: la primera lectura no registra nada");

        _reloj.Avanzar(Rotacion);
        _lectura = Falla;
        await ClaveDeFirmaAsync(firmante);

        _registro.DebeEstarLimpioDeDatosPersonales(Correo);
        var entrada = _registro.Entradas.Should().ContainSingle().Which;
        entrada.Nivel.Should().Be(LogLevel.Error);
        entrada.Contenido.Should().Contain("se sigue firmando con la anterior")
            .And.Contain("CodigoError=ContextoRls.RelecturaClaveFallida")
            .And.Contain($"Diagnostico={nameof(IOException)}");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task Tras_una_relectura_fallida_solo_se_firma_si_la_clave_dura_mas_que_el_token(int segundosDeMas, bool firma)
    {
        var anterior = Clave(Rotacion + Ttl + TimeSpan.FromSeconds(segundosDeMas));
        var firmante = await FirmanteConClaveAsync(anterior);

        _reloj.Avanzar(Rotacion);
        _lectura = Falla;

        (await ClaveDeFirmaAsync(firmante)).Should().BeSameAs(firma ? anterior : null);
        _lecturas.Should().Be(2, "control: sí se intentó releer");
    }

    [Fact]
    public async Task La_clave_que_deja_de_cubrir_un_token_durante_la_espera_ya_no_firma()
    {
        var anterior = Clave(Rotacion + Ttl + TimeSpan.FromSeconds(10));
        var firmante = await FirmanteConClaveAsync(anterior);
        _reloj.Avanzar(Rotacion);
        _lectura = Falla;
        (await ClaveDeFirmaAsync(firmante)).Should().BeSameAs(anterior, "control: aún cubre un token");

        _reloj.Avanzar(TimeSpan.FromSeconds(10));

        (await ClaveDeFirmaAsync(firmante)).Should().BeNull();
        _lecturas.Should().Be(2, "control: sigue dentro de la espera");
    }

    /// <summary>
    /// Con cadena propietaria, además, falla el registro de respaldo: es un error, pero la base ya había respondido que
    /// no hay clave.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("cadena propietaria sin formato")]
    public async Task Si_la_base_responde_que_no_hay_clave_la_anterior_se_descarta(string? cadenaPropietaria)
    {
        var firmante = await FirmanteConClaveAsync(Clave(ClaveContextoRls.VigenciaPorDefecto), cadenaPropietaria);

        _reloj.Avanzar(Rotacion);
        _lectura = () => Task.FromResult<ClaveContextoLeida?>(null);
        (await ClaveDeFirmaAsync(firmante)).Should().BeNull("la clave está retirada, aunque su fecha no haya vencido");

        _reloj.Avanzar(Espera);
        _lectura = Falla;
        (await ClaveDeFirmaAsync(firmante)).Should().BeNull("una relectura fallida no recupera la clave descartada");
        _lecturas.Should().Be(3, "control: sí se intentó releer");
    }

    /// <summary>
    /// La invalidación llega con la relectura en vuelo y otro comando esperando su turno. Sin invalidación, los dos
    /// firman con la anterior: es el control de que lo que la descarta es la invalidación y no el fallo.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_relectura_fallida_que_termina_tras_una_invalidacion_no_recupera_la_clave(bool invalidada)
    {
        var anterior = Clave(ClaveContextoRls.VigenciaPorDefecto);
        var esperada = invalidada ? null : anterior;
        var firmante = await FirmanteConClaveAsync(anterior);
        _reloj.Avanzar(Rotacion);
        var enVuelo = new TaskCompletionSource<ClaveContextoLeida?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _lectura = () => enVuelo.Task;

        var relectura = ClaveDeFirmaAsync(firmante);
        var enEspera = ClaveDeFirmaAsync(firmante);
        _lecturas.Should().Be(2, "control: una relectura en vuelo y el otro comando detrás de ella");
        if (invalidada)
            firmante.InvalidarClave(_conexion);
        enVuelo.SetException(new IOException(Correo));

        (await relectura).Should().BeSameAs(esperada);
        (await enEspera).Should().BeSameAs(esperada);

        _reloj.Avanzar(Espera);
        _lectura = Falla;
        (await ClaveDeFirmaAsync(firmante)).Should().BeSameAs(esperada, "el siguiente fallo tampoco la recupera");
        _lecturas.Should().Be(3);
    }

    private static Task<ClaveContextoLeida?> Falla() =>
        Task.FromException<ClaveContextoLeida?>(new IOException(Correo));

    private ClaveContextoLeida Clave(TimeSpan vigencia) =>
        new(Guid.NewGuid(), new byte[32], _reloj.GetUtcNow() + vigencia);

    private Task<ClaveContextoLeida?> ClaveDeFirmaAsync(FirmanteContextoRls firmante) =>
        firmante.ClaveParaAsync(_conexion, CancellationToken.None);

    /// <summary>Un firmante que ya leyó <paramref name="clave"/> y la tiene en memoria.</summary>
    private async Task<FirmanteContextoRls> FirmanteConClaveAsync(ClaveContextoLeida clave, string? cadenaPropietaria = null)
    {
        var firmante = new FirmanteContextoRls(
            cadenaPropietaria, new EphemeralDataProtectionProvider(), _reloj, Ttl, Rotacion, _registro,
            (_, _) =>
            {
                _lecturas++;
                return _lectura();
            });
        _lectura = () => Task.FromResult<ClaveContextoLeida?>(clave);
        (await ClaveDeFirmaAsync(firmante)).Should().BeSameAs(clave, "control: la primera lectura deja la clave en memoria");
        return firmante;
    }
}

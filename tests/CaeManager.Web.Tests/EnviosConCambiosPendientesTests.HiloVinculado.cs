using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.VincularConversacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// La conversación se vincula a otra mientras el proveedor acepta el mensaje: dónde consta. Qué vínculo se sigue lo prueba
/// <c>DestinoDeVinculacionTests</c>; el bloqueo de las dos conversaciones, <c>PuertaEnvioConversacionBajoRlsTests</c>.
/// </summary>
public partial class EnviosConCambiosPendientesTests
{
    [Theory]
    [InlineData(WhatsApp)]
    [InlineData(Migracion)]
    public async Task Si_la_de_destino_se_vincula_despues_a_otra_el_mensaje_queda_en_la_ultima(string via)
    {
        await using var circuito = await AbrirAsync(via);
        var intermedia = await SembrarHiloDeWhatsAppAsync();
        ProveedorDe(via).AlAceptar = async () =>
        {
            await VincularAsync(_hiloId, intermedia);
            await VincularAsync(intermedia, _otroHiloId);
        };

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue();

        await SoloConstaEnAsync(_otroHiloId);
        _trazas.Errores.Should().BeEmpty();
        _trazas.Todas.Should().NotContain(t => t.Contains("se vinculó a otra"));
    }

    [Theory]
    [InlineData("otro titular")]
    [InlineData("no se ve desde el Tenant")]
    public async Task Si_no_se_puede_escribir_en_la_de_destino_el_mensaje_queda_en_la_suya_y_se_traza(string motivo)
    {
        await using var circuito = await AbrirAsync(WhatsApp);
        ProveedorDe(WhatsApp).AlAceptar = async () =>
        {
            await VincularAsync(_hiloId, _otroHiloId);
            await using var otro = CrearContexto(_tenant);
            if (motivo == "otro titular")
                (await otro.Conversaciones.SingleAsync(c => c.Id == _otroHiloId)).AsignarCliente(Guid.NewGuid());
            else
                await otro.Conversaciones.Where(c => c.Id == _otroHiloId).ExecuteUpdateAsync(s => s.SetProperty(c => c.TenantId, Guid.NewGuid()));
            await otro.SaveChangesAsync();
        };

        (await EnviarAceptadoAsync(Peticion(WhatsApp), circuito)).EsExitoso.Should().BeTrue("repetirlo lo enviaría otra vez");

        await ConstaEnLaSuyaConTrazaAsync();
    }

    /// <summary>La de destino cambia de titular entre decidir que se escribe en ella y cargarla: el guardado no chocaría.</summary>
    [Fact]
    public async Task Si_la_de_destino_se_reasigna_antes_de_cargarla_el_mensaje_queda_en_la_suya_y_se_traza()
    {
        await using var circuito = await AbrirAsync(WhatsApp);
        ProveedorDe(WhatsApp).AlAceptar = () => VincularAsync(_hiloId, _otroHiloId);
        var reasignada = false;

        (await EnviarAceptadoAsync(Peticion(WhatsApp), circuito, servicios => ConAviso(servicios, circuito).AlReleer = async () =>
        {
            if (reasignada)
                return;
            reasignada = true;
            await using var otro = CrearContexto(_tenant);
            (await otro.Conversaciones.SingleAsync(c => c.Id == _otroHiloId)).AsignarCliente(Guid.NewGuid());
            await otro.SaveChangesAsync();
        })).EsExitoso.Should().BeTrue();

        reasignada.Should().BeTrue("control del instrumento");
        await ConstaEnLaSuyaConTrazaAsync();
    }

    /// <summary>
    /// En el intento que bloquea, la de destino cambia de titular entre buscarla y bloquearla, o algo falla al seguir el vínculo: tras
    /// un fallo, la transacción ya no sirve y se escribe en otra. El cambio va por la conexión del circuito porque SQLite no deja
    /// escribir a otra con la transacción abierta.
    /// </summary>
    [Theory]
    [InlineData("cambia de titular", 1)]
    [InlineData("no se puede averiguar cuál es", 2)]
    [InlineData("no se puede cargar", 2)]
    public async Task Si_el_intento_que_bloquea_no_puede_escribir_en_la_de_destino_el_mensaje_queda_en_la_suya_y_se_traza(
        string motivo, int transaccionesEsperadas)
    {
        var choques = 0;
        await using var circuito = await AbrirAsync(WhatsApp, ChocanLosQueComparan(
            () => ++choques < 3 ? AsignarDesdeOtroCircuitoAsync(Guid.NewGuid()) : VincularAsync(_hiloId, _otroHiloId), via: WhatsApp));
        var transacciones = new CuentaTransacciones(circuito);
        var ocurrido = false;

        void FallarUnaVez()
        {
            if (choques < 3 || ocurrido)
                return;
            ocurrido = true;
            throw new InvalidOperationException("La base no responde.");
        }

        (await EnviarAceptadoAsync(Peticion(WhatsApp), circuito, servicios =>
        {
            servicios.AddSingleton<ITransaccionDeComando>(transacciones);
            var aviso = ConAviso(servicios, circuito);
            if (motivo == "cambia de titular")
                aviso.AlBloquearPorId = async id =>
                {
                    if (id != _otroHiloId)
                        return;
                    ocurrido = true;
                    Guid? otroTitular = Guid.NewGuid();
                    await circuito.Conversaciones.Where(c => c.Id == id).ExecuteUpdateAsync(s => s.SetProperty(c => c.ClienteId, otroTitular));
                };
            else if (motivo == "no se puede cargar")
                aviso.AlReleer = () =>
                {
                    FallarUnaVez();
                    return Task.CompletedTask;
                };
            else
                aviso.AlLeerElAncla = FallarUnaVez;
        })).EsExitoso.Should().BeTrue();

        (choques, ocurrido).Should().Be((3, true), "control del instrumento");
        transacciones.Abiertas.Should().Be(transaccionesEsperadas);
        await ConstaEnLaSuyaConTrazaAsync();
    }

    /// <summary>
    /// Falla la carga en los dos intentos que comparan y siguen al primero. Si era la de destino, queda la suya; si ya era la suya,
    /// no hay otra en la que escribir ni más intentos.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_no_se_puede_cargar_al_comparar_solo_la_de_destino_da_otro_intento(bool vinculada)
    {
        await using var circuito = await AbrirAsync(WhatsApp);
        ProveedorDe(WhatsApp).AlAceptar = () =>
            vinculada ? VincularAsync(_hiloId, _otroHiloId) : AsignarDesdeOtroCircuitoAsync(Guid.NewGuid());
        var transacciones = new CuentaTransacciones(circuito);
        var cargas = 0;

        (await EnviarAceptadoAsync(Peticion(WhatsApp), circuito, servicios =>
        {
            servicios.AddSingleton<ITransaccionDeComando>(transacciones);
            ConAviso(servicios, circuito).AlReleer = () =>
                ++cargas <= 2 ? throw new InvalidOperationException("La base no responde.") : Task.CompletedTask;
        })).EsExitoso.Should().BeTrue("repetirlo lo enviaría otra vez");

        (cargas, transacciones.Abiertas).Should().Be(vinculada ? (3, 1) : (2, 0));
        if (vinculada)
            await ConstaEnLaSuyaConTrazaAsync();
        else
            _trazas.Errores.Should().ContainSingle();
    }

    private sealed class CuentaTransacciones(CaeManagerDbContext circuito) : ITransaccionDeComando
    {
        private readonly TransaccionDeComando _real = new(circuito);

        public int Abiertas { get; private set; }

        public Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            Abiertas++;
            return _real.EjecutarAsync(operacion, cancellationToken);
        }

        public Task<Result> EjecutarConRecuperacionAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private async Task ConstaEnLaSuyaConTrazaAsync()
    {
        await SoloConstaEnAsync(_hiloId);
        _trazas.Errores.Should().BeEmpty();
        _trazas.Todas.Should().ContainSingle(t => t.Contains("se vinculó a otra") && t.Contains(_hiloId.ToString()));
    }

    /// <summary>El segundo intento lo guarda en la de destino y se pierde la respuesta: el tercero lo encuentra allí.</summary>
    [Theory]
    [InlineData(WhatsApp)]
    [InlineData(Migracion)]
    public async Task Si_se_pierde_la_confirmacion_del_guardado_en_la_de_destino_el_mensaje_no_se_duplica(string via)
    {
        var guardado = new FallaElRegistro(ProveedorDe(via), veces: 1, yaConfirmado: true);
        await using var circuito = await AbrirAsync(via, guardado);
        ProveedorDe(via).AlAceptar = () => VincularAsync(_hiloId, _otroHiloId);

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue();

        (guardado.Intentos, guardado.Fallos).Should().Be((2, 1), "control del instrumento: chocó uno y el otro falló ya confirmado");
        await SoloConstaEnAsync(_otroHiloId);
        _trazas.Errores.Should().BeEmpty();
    }

    /// <summary>Se vincula justo antes del tercer guardado: solo lo ve el intento que no compara la versión.</summary>
    [Theory]
    [InlineData(WhatsApp, false)]
    [InlineData(WhatsApp, true)]
    [InlineData(Migracion, false)]
    [InlineData(Migracion, true)]
    public async Task Si_se_vincula_antes_del_ultimo_intento_el_mensaje_queda_en_la_de_destino_con_su_fecha(string via, bool laBaseLoRepite)
    {
        var choques = 0;
        await using var circuito = await AbrirAsync(via, ChocanLosQueComparan(
            () => ++choques < 3 ? AsignarDesdeOtroCircuitoAsync(Guid.NewGuid()) : VincularAsync(_hiloId, _otroHiloId), via: via));
        var transaccion = new SeRepiteTrasConfirmarse(circuito);

        (await EnviarAceptadoAsync(Peticion(via), circuito, servicios =>
        {
            if (laBaseLoRepite)
                servicios.AddSingleton<ITransaccionDeComando>(transaccion);
        })).EsExitoso.Should().BeTrue();

        (choques, transaccion.Confirmados).Should().Be((3, laBaseLoRepite ? 1 : 0), "control del instrumento");
        var mensaje = await SoloConstaEnAsync(_otroHiloId);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _otroHiloId)).FechaUltimoMensajeUtc.Should().Be(mensaje.FechaUtc);
        _trazas.Errores.Should().BeEmpty();
    }

    /// <summary>No saber a cuál se vinculó no deja el mensaje sin registrar.</summary>
    [Fact]
    public async Task Si_no_se_puede_leer_a_cual_se_vinculo_el_mensaje_queda_en_la_suya()
    {
        await using var circuito = await AbrirAsync(WhatsApp);
        var vinculada = false;
        ProveedorDe(WhatsApp).AlAceptar = async () =>
        {
            await VincularAsync(_hiloId, _otroHiloId);
            vinculada = true;
        };

        (await EnviarAceptadoAsync(Peticion(WhatsApp), circuito, servicios => ConAviso(servicios, circuito).AlLeerElAncla = () =>
        {
            if (vinculada)
                throw new InvalidOperationException("La base no responde.");
        })).EsExitoso.Should().BeTrue();

        await SoloConstaEnAsync(_hiloId);
        _trazas.Errores.Should().BeEmpty();
        _trazas.Todas.Should().ContainSingle(t => t.Contains("no se pudo comprobar") && t.Contains(_hiloId.ToString()));
    }

    /// <summary>Lo hace otra persona, con el comando real y en su propio circuito.</summary>
    private async Task VincularAsync(Guid origen, Guid destino)
    {
        await using var otro = CrearContexto(_tenant);
        (await EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarAsync(new VincularConversacionCommand(origen, destino), otro, Cartera))
            .EsExitoso.Should().BeTrue();
    }

    /// <summary>Del mismo Cliente empresarial y la misma línea que <see cref="_hiloId"/>: puede vincularse a otra.</summary>
    private async Task<Guid> SembrarHiloDeWhatsAppAsync()
    {
        await using var siembra = CrearContexto(_tenant);
        var linea = (await siembra.Conversaciones.SingleAsync(c => c.Id == _hiloId)).ConexionIntegracionId!.Value;
        var hilo = Conversacion.CrearWhatsApp("+34600000002", linea, _clienteEmpresarialEnCartera, null);
        siembra.Add(hilo);
        await siembra.SaveChangesAsync();
        return hilo.Id;
    }

    private async Task<Mensaje> SoloConstaEnAsync(Guid conversacionId)
    {
        await using var lectura = CrearContexto(_tenant);
        var mensaje = (await lectura.Mensajes.IgnoreQueryFilters().Where(m => m.Direccion == DireccionMensaje.Saliente).ToListAsync())
            .Should().ContainSingle().Subject;
        mensaje.ConversacionId.Should().Be(conversacionId);
        return mensaje;
    }
}
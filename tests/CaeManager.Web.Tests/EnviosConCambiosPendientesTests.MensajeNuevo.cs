using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Un correo nuevo ya aceptado consta, en la conversación en la que el proveedor lo agrupa o en una nueva, o deja una traza
/// para reconciliarlo. En ningún caso sale como error: invitaría a mandarlo otra vez.
/// </summary>
public partial class EnviosConCambiosPendientesTests
{
    /// <summary>El hilo que devuelve el proveedor de prueba a un mensaje nuevo.</summary>
    private const string HiloDelMensajeNuevo = "hilo-nuevo";

    [Fact]
    public async Task Un_correo_nuevo_que_se_suma_a_una_conversacion_consta_aunque_otra_persona_la_guarde_entre_medias()
    {
        var ejecutivo = Guid.NewGuid();
        await using var circuito = await AbrirMensajeNuevoAsync(existente: true, UnaVez(() => AsignarDesdeOtroCircuitoAsync(ejecutivo)));

        var resultado = await EnviarNuevoAsync(circuito);

        resultado.EsExitoso.Should().BeTrue("un choque invitaría a repetir un correo que ya salió");
        resultado.Valor.Should().Be(_hiloId);
        await ConstaUnaVezAsync(_hiloId);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).EjecutivoAsignadoId.Should().Be(ejecutivo);
        _trazas.Errores.Should().BeEmpty();
        circuito.ChangeTracker.HasChanges().Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_correo_nuevo_sin_nada_entre_medias_consta(bool existente)
    {
        await using var circuito = await AbrirMensajeNuevoAsync(existente);

        var resultado = await EnviarNuevoAsync(circuito);

        resultado.EsExitoso.Should().BeTrue();
        await ConstaUnaVezAsync(resultado.Valor);
        if (existente)
            resultado.Valor.Should().Be(_hiloId);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == resultado.Valor)).FechaUltimoMensajeUtc
            .Should().Be((await lectura.Mensajes.SingleAsync(m => m.Direccion == DireccionMensaje.Saliente)).FechaUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_correo_nuevo_consta_aunque_la_persona_salga_de_la_pantalla_al_aceptarse(bool existente)
    {
        await using var circuito = await AbrirMensajeNuevoAsync(existente);
        using var corte = new CancellationTokenSource();
        ProveedorDe(Correo).AlAceptar = () =>
        {
            corte.Cancel();
            return Task.CompletedTask;
        };

        var resultado = await EnviarNuevoAsync(circuito, cancellationToken: corte.Token);

        resultado.EsExitoso.Should().BeTrue();
        await ConstaUnaVezAsync(resultado.Valor);
    }

    /// <summary>El fallo llega antes de escribir o con lo escrito ya confirmado.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Un_correo_nuevo_consta_una_sola_vez_aunque_falle_el_primer_guardado(bool existente, bool yaConfirmado)
    {
        var guardado = new FallaElRegistro(ProveedorDe(Correo), veces: 1, yaConfirmado);
        await using var circuito = await AbrirMensajeNuevoAsync(existente, guardado);

        var resultado = await EnviarNuevoAsync(circuito);

        guardado.Fallos.Should().Be(1, "control del instrumento");
        resultado.EsExitoso.Should().BeTrue();
        await ConstaUnaVezAsync(resultado.Valor);
        _trazas.Errores.Should().BeEmpty("el mensaje consta: no hay nada que reconciliar");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_no_se_puede_registrar_un_correo_nuevo_no_devuelve_error_y_la_traza_dice_como_encontrarlo(bool existente)
    {
        await using var circuito = await AbrirMensajeNuevoAsync(existente, new FallaElRegistro(ProveedorDe(Correo), veces: int.MaxValue));

        var resultado = await EnviarNuevoAsync(circuito);

        resultado.EsExitoso.Should().BeTrue("repetirlo lo enviaría otra vez");
        resultado.Valor.Should().Be(Guid.Empty, "no consta en ninguna conversación, y la que había puede haber cambiado de titular");
        await NoConstaYSePuedeReconciliarAsync(circuito);
        _trazas.Todas.Should().NotContain(t => t.Contains(Destinatario) || t.Contains(Texto));
    }

    /// <summary>La respuesta de la contraparte entra antes que el registro y crea la conversación del mismo hilo.</summary>
    [Fact]
    public async Task Si_la_respuesta_crea_antes_la_conversacion_el_correo_nuevo_se_suma_a_ella()
    {
        await using var circuito = await AbrirMensajeNuevoAsync(existente: false, UnaVez(() => SembrarHiloAsync(_clienteEmpresarialEnCartera)));
        // El esquema de la prueba no crea los índices; este es el de ConversacionConfiguration, con su filtro.
        await circuito.Database.ExecuteSqlRawAsync(
            "CREATE UNIQUE INDEX UX_Hilo ON Conversaciones (TenantId, ConexionIntegracionId, HiloExternoId) WHERE Estado <> 3 AND NOT EstaEliminado");

        var resultado = await EnviarNuevoAsync(circuito);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(_hiloId);
        await ConstaUnaVezAsync(_hiloId);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.CountAsync(c => c.HiloExternoId == HiloDelMensajeNuevo)).Should().Be(1);
    }

    /// <summary>De otro titular desde el principio, o porque otra persona lo reasigna antes de que se guarde el mensaje.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task En_una_conversacion_de_otro_titular_no_se_escribe_ni_se_invita_a_repetir(bool reasignadaEntreMedias)
    {
        var otroTitular = Guid.NewGuid();
        await using var circuito = await AbrirMensajeNuevoAsync(
            existente: true, reasignadaEntreMedias ? [UnaVez(() => ReasignarElHiloAsync(otroTitular))] : []);
        if (!reasignadaEntreMedias)
            await ReasignarElHiloAsync(otroTitular);
        var almacen = new AlmacenQueFalla("ninguno");

        var resultado = await EnviarNuevoAsync(circuito, [Pdf("uno.pdf")], servicios => servicios.AddSingleton<IFileStorageService>(almacen));

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(Guid.Empty, "enlazar esa conversación la mostraría a quien no la lleva");
        await NoConstaYSePuedeReconciliarAsync(circuito);
        _trazas.Errores.Should().Contain(t => t.Contains("otro titular"));
        almacen.Eliminados.Should().Be(1, "se confirma que ningún mensaje referencia el archivo");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_correo_nuevo_consta_aunque_fallen_un_adjunto_y_la_identificacion_del_destinatario(bool existente)
    {
        await using var circuito = await AbrirMensajeNuevoAsync(existente);

        var resultado = await EnviarNuevoAsync(circuito, [Pdf("uno.pdf"), Pdf("nombre-que-falla.pdf"), Pdf("tres.pdf")], servicios =>
        {
            servicios.AddSingleton<IFileStorageService>(new AlmacenQueFalla("nombre-que-falla.pdf"));
            servicios.AddSingleton<IResolucionParticipanteConversacionService, ResolucionQueFalla>();
        });

        resultado.EsExitoso.Should().BeTrue();
        await ConstaUnaVezAsync(resultado.Valor);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.AdjuntosMensaje.OrderBy(a => a.NombreArchivo).Select(a => a.NombreArchivo).ToListAsync()).Should().Equal("tres.pdf", "uno.pdf");
        (await lectura.ParticipantesConversacion.SingleAsync(p => p.ConversacionId == resultado.Valor)).TipoOrigen
            .Should().Be(TipoParticipanteOrigen.Desconocido);
        _trazas.Errores.Should().ContainSingle().Which.Should().Contain("adjunto número 2").And.Contain("borrador-1").And.NotContain("nombre-que-falla");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_el_circuito_pasa_a_otra_cuenta_el_correo_nuevo_no_se_escribe_con_ella(bool existente)
    {
        var cuenta = new CuentaDelCircuito();
        var resolucion = new ResolucionConAviso(_ => Task.CompletedTask);
        await using var circuito = await AbrirMensajeNuevoAsync(existente);
        ProveedorDe(Correo).AlAceptar = () => cuenta.CambiarAsync();

        var resultado = await EnviarNuevoAsync(circuito, ademas: servicios =>
        {
            servicios.AddSingleton<ICurrentUserService>(cuenta);
            servicios.AddSingleton<IResolucionParticipanteConversacionService>(resolucion);
        });

        resultado.EsExitoso.Should().BeTrue();
        resolucion.Llamadas.Should().Be(0, "tampoco se lee con ella de quién es cada dirección");
        await NoConstaYSePuedeReconciliarAsync(circuito);
    }

    [Fact]
    public async Task Si_todos_los_guardados_chocan_el_correo_nuevo_consta_sin_pisar_la_conversacion()
    {
        var ejecutivo = Guid.NewGuid();
        await using var circuito = await AbrirMensajeNuevoAsync(existente: true, ChocanLosQueComparan(() => AsignarDesdeOtroCircuitoAsync(ejecutivo = Guid.NewGuid())));

        (await EnviarNuevoAsync(circuito)).EsExitoso.Should().BeTrue();

        await ConstaUnaVezAsync(_hiloId);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).EjecutivoAsignadoId.Should().Be(ejecutivo);
    }

    /// <summary>
    /// El último intento no compara la versión. Con el mensaje a punto de guardarse, otra persona pasa el hilo a otro Cliente
    /// empresarial: si pudiera, el mensaje quedaría en su cartera. Aquí todos los contextos comparten la conexión y SQLite no
    /// hace esperar a nadie, así que se comprueba que se guarda en la misma transacción que obtuvo el bloqueo; que esa
    /// transacción hace esperar a la reasignación lo mide <c>BloqueoDelTitularDeLaConversacionTests</c> en PostgreSQL.
    /// </summary>
    [Fact]
    public async Task En_el_ultimo_intento_nadie_puede_reasignar_el_hilo_entre_comprobarlo_y_guardar_el_mensaje()
    {
        var (ultimo, reasignado) = (false, false);
        Guid? conElBloqueo = null;
        CaeManagerDbContext? contexto = null;
        async Task ReasignarSiPuedeAsync()
        {
            // La fila es de quien está registrando el mensaje hasta que termine su transacción.
            if (conElBloqueo is not null && contexto!.Database.CurrentTransaction?.TransactionId == conElBloqueo)
                return;
            await ReasignarElHiloAsync(Guid.NewGuid());
            reasignado = true;
        }

        await using var circuito = await AbrirMensajeNuevoAsync(existente: true, ChocanLosQueComparan(
            () => AsignarDesdeOtroCircuitoAsync(Guid.NewGuid()),
            () =>
            {
                ultimo = true;
                return ReasignarSiPuedeAsync();
            }));
        contexto = circuito;

        var resultado = await EnviarNuevoAsync(circuito, ademas: servicios => ConAviso(servicios, circuito).AlBloquear = () =>
        {
            conElBloqueo = circuito.Database.CurrentTransaction?.TransactionId;
            return Task.CompletedTask;
        });

        ultimo.Should().BeTrue("control del instrumento: se llegó al intento que no compara");
        reasignado.Should().BeFalse("el mensaje habría quedado en la cartera de otro Cliente empresarial");
        resultado.Valor.Should().Be(_hiloId);
        await ConstaUnaVezAsync(_hiloId);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).ClienteId.Should().Be(_clienteEmpresarialEnCartera);
    }

    /// <summary>Reasignado o cerrado después de leerlo y antes de bloquearlo: el bloqueo lo detecta y se vuelve a buscar.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_el_hilo_cambia_antes_de_bloquearlo_el_ultimo_intento_no_escribe_en_el(bool seCierra)
    {
        await using var circuito = await AbrirMensajeNuevoAsync(
            existente: true, ChocanLosQueComparan(() => AsignarDesdeOtroCircuitoAsync(Guid.NewGuid())));
        var bloqueos = 0;

        var resultado = await EnviarNuevoAsync(circuito, ademas: servicios => ConAviso(servicios, circuito).AlBloquear = async () =>
        {
            // Por la conexión del circuito: SQLite no admite otra escritura con su transacción abierta.
            if (bloqueos++ > 0)
                return;
            var hilo = circuito.Conversaciones.Where(c => c.Id == _hiloId);
            _ = seCierra
                ? await hilo.ExecuteUpdateAsync(s => s.SetProperty(c => c.Estado, EstadoConversacion.Cerrada))
                : await hilo.ExecuteUpdateAsync(s => s.SetProperty(c => c.ClienteId, Guid.NewGuid()));
        });

        bloqueos.Should().Be(1, "control del instrumento");
        resultado.EsExitoso.Should().BeTrue();
        if (seCierra)
        {
            resultado.Valor.Should().NotBe(_hiloId).And.NotBe(Guid.Empty, "abre una conversación nueva del mismo titular");
            await ConstaUnaVezAsync(resultado.Valor);
            return;
        }

        resultado.Valor.Should().Be(Guid.Empty);
        await NoConstaYSePuedeReconciliarAsync(circuito);
        _trazas.Errores.Should().Contain(t => t.Contains("otro titular"));
    }

    /// <summary>
    /// El primer intento validó el hilo, pero chocó porque otra persona lo pasó a otro Cliente empresarial. Sin poder volver a
    /// leerlo no se sabe de quién es, y enlazarlo lo mostraría a quien no lo lleva.
    /// </summary>
    [Fact]
    public async Task Un_hilo_reasignado_que_no_se_puede_volver_a_leer_no_se_devuelve()
    {
        var reasignado = false;
        await using var circuito = await AbrirMensajeNuevoAsync(existente: true, UnaVez(async () =>
        {
            await ReasignarElHiloAsync(Guid.NewGuid());
            reasignado = true;
        }));

        var resultado = await EnviarNuevoAsync(circuito, ademas: servicios => ConAviso(servicios, circuito).AlBuscarElHilo = () =>
        {
            if (reasignado)
                throw new InvalidOperationException("La base no responde.");
        });

        reasignado.Should().BeTrue("control del instrumento");
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(Guid.Empty);
        await NoConstaYSePuedeReconciliarAsync(circuito);
    }

    /// <summary>
    /// Otra persona cargó la conversación antes de que constara el mensaje y la reasigna después, sin saber que está. Si
    /// prosperara, se lo llevaría a la cartera de otro Cliente empresarial. La conversación tiene ya un mensaje posterior: su
    /// fecha no avanza, así que lo único que puede hacer chocar a la reasignación es que registrar el mensaje renueve la versión.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_reasignacion_cargada_antes_de_que_conste_el_mensaje_choca_al_guardarse(bool enElUltimoIntento)
    {
        CaeManagerDbContext? otraPersona = null;
        Conversacion? cargada = null;
        async Task CargarAsync()
        {
            otraPersona!.ChangeTracker.Clear();
            cargada = await otraPersona.Conversaciones.SingleAsync(c => c.Id == _hiloId);
        }

        var choques = 0;
        await using var circuito = await AbrirMensajeNuevoAsync(existente: true, enElUltimoIntento
            ? [ChocanLosQueComparan(async () =>
            {
                choques++;
                await AsignarDesdeOtroCircuitoAsync(Guid.NewGuid());
                // Lo que lee tras el último choque es lo mismo que encontrará el intento que no compara.
                await CargarAsync();
            })]
            : []);
        await using var otro = otraPersona = CrearContexto(_tenant);
        await circuito.Conversaciones.Where(c => c.Id == _hiloId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.FechaUltimoMensajeUtc, DateTime.UtcNow.AddDays(1)));
        await circuito.Entry(circuito.Conversaciones.Local.Single(c => c.Id == _hiloId)).ReloadAsync();
        await CargarAsync();

        var resultado = await EnviarNuevoAsync(circuito);

        choques.Should().Be(enElUltimoIntento ? 3 : 0, "control del instrumento");
        resultado.Valor.Should().Be(_hiloId);
        cargada!.AsignarCliente(Guid.NewGuid());
        var reasignar = () => otraPersona.SaveChangesAsync();
        await reasignar.Should().ThrowAsync<DbUpdateConcurrencyException>("se decidió sin conocer el mensaje que ahora consta");
        await ConstaUnaVezAsync(_hiloId);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).ClienteId.Should().Be(_clienteEmpresarialEnCartera);
    }

    /// <summary>
    /// Todos los intentos validan el hilo y fallan sin decir por qué, y en el último ya es de otro Cliente empresarial: que el
    /// fallo no sea un choque de versiones no confirma de quién es.
    /// </summary>
    [Fact]
    public async Task Un_hilo_reasignado_durante_un_fallo_que_no_es_un_choque_no_se_devuelve()
    {
        var guardados = 0;
        await using var circuito = await AbrirMensajeNuevoAsync(existente: true, new AlGuardarLoAceptado(ProveedorDe(Correo), async (_, _) =>
        {
            if (++guardados == 3)
                await ReasignarElHiloAsync(Guid.NewGuid());
            throw new DbUpdateException("Se cortó la conexión.");
        }));

        var resultado = await EnviarNuevoAsync(circuito);

        guardados.Should().Be(3, "control del instrumento: el último intento es el que coincide con la reasignación");
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(Guid.Empty, "enlazar esa conversación la mostraría a quien no la lleva");
        await NoConstaYSePuedeReconciliarAsync(circuito);
    }

    /// <summary>
    /// Identificar al destinatario falla. Como en PostgreSQL, si la consulta que falla va dentro de una transacción, la deja
    /// abortada aunque se capture su excepción, y nada de lo que se guarde después en ella se confirma. SQLite no lo hace.
    /// </summary>
    [Fact]
    public async Task Que_falle_la_identificacion_no_impide_que_el_ultimo_intento_registre_el_mensaje()
    {
        CaeManagerDbContext? contexto = null;
        var (abortada, ultimo) = (false, false);
        var resolucion = new ResolucionConAviso(_ =>
        {
            abortada |= contexto!.Database.CurrentTransaction is not null;
            throw new TimeoutException("La base no respondió a tiempo.");
        });
        await using var circuito = await AbrirMensajeNuevoAsync(existente: true, ChocanLosQueComparan(
            () => AsignarDesdeOtroCircuitoAsync(Guid.NewGuid()),
            () =>
            {
                ultimo = true;
                return abortada
                    ? throw new DbUpdateException("La transacción está abortada.", new RechazoDeLaBase("25P02"))
                    : Task.CompletedTask;
            }));
        contexto = circuito;

        var resultado = await EnviarNuevoAsync(
            circuito, ademas: servicios => servicios.AddSingleton<IResolucionParticipanteConversacionService>(resolucion));

        ultimo.Should().BeTrue("control del instrumento: se llegó al intento que guarda en una transacción");
        resultado.Valor.Should().Be(_hiloId);
        await ConstaUnaVezAsync(_hiloId);
        resolucion.Llamadas.Should().Be(1, "se resuelve una vez para todos los intentos");
        await using var lectura = CrearContexto(_tenant);
        (await lectura.ParticipantesConversacion.SingleAsync(p => p.ConversacionId == _hiloId)).TipoOrigen
            .Should().Be(TipoParticipanteOrigen.Desconocido);
    }

    /// <summary>
    /// El último intento se confirma, se pierde la respuesta y la base lo repite entero: la repetición encuentra el mensaje, y la
    /// conversación tiene que quedar igualmente con su fecha.
    /// </summary>
    [Fact]
    public async Task Si_el_ultimo_intento_se_repite_tras_confirmarse_la_fecha_del_ultimo_mensaje_se_adelanta()
    {
        await using var circuito = await AbrirMensajeNuevoAsync(
            existente: true, ChocanLosQueComparan(() => AsignarDesdeOtroCircuitoAsync(Guid.NewGuid())));
        var transaccion = new SeRepiteTrasConfirmarse(circuito);

        var resultado = await EnviarNuevoAsync(circuito, ademas: servicios => servicios.AddSingleton<ITransaccionDeComando>(transaccion));

        transaccion.Confirmados.Should().Be(1, "control del instrumento: la primera vez se confirmó y la segunda no guardó nada");
        resultado.Valor.Should().Be(_hiloId);
        await ConstaUnaVezAsync(_hiloId);
    }

    /// <summary>Lo ajeno estaba antes de empezar, o aparece mientras el proveedor crea el borrador.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_cambios_sin_guardar_en_otra_conversacion_el_correo_nuevo_no_sale_ni_los_guarda(bool alCrearElBorrador)
    {
        await using var circuito = await AbrirMensajeNuevoAsync(existente: true);
        var ajena = circuito.Conversaciones.Local.Single(c => c.Id == _otroHiloId);
        if (alCrearElBorrador)
            ProveedorDe(Correo).AlCrearElBorrador = () => ajena.Asignar(Guid.NewGuid());
        else
            ajena.Asignar(Guid.NewGuid());

        await NadaHaSalidoAsync(Correo, await EnviarNuevoAsync(circuito));

        // Lo que aparece durante un Command que falla lo deshace la restauración común a todos: solo se conserva lo de antes.
        if (!alCrearElBorrador)
            circuito.Entry(ajena).State.Should().Be(EntityState.Modified);
        else
            ProveedorDe(Correo).Borradores.Should().Be(1, "control del instrumento: la primera comprobación lo dejó pasar");
    }

    private async Task<CaeManagerDbContext> AbrirMensajeNuevoAsync(bool existente, params IInterceptor[] delante)
    {
        var circuito = await AbrirAsync(Correo, delante);
        if (existente)
        {
            await SembrarHiloAsync(_clienteEmpresarialEnCartera);
            await circuito.Conversaciones.LoadAsync();
        }

        return circuito;
    }

    /// <summary>La conversación del hilo en el que el proveedor agrupa el mensaje: pasa a ser <see cref="_hiloId"/>.</summary>
    private async Task SembrarHiloAsync(Guid titular)
    {
        await using var siembra = CrearContexto(_tenant);
        var hilo = new Conversacion("Documentación", titular);
        hilo.AsociarConexion(_buzonId, HiloDelMensajeNuevo);
        _hiloId = hilo.Id;
        siembra.Add(hilo);
        await siembra.SaveChangesAsync();
    }

    private async Task ReasignarElHiloAsync(Guid titular)
    {
        await using var otro = CrearContexto(_tenant);
        (await otro.Conversaciones.SingleAsync(c => c.Id == _hiloId)).AsignarCliente(titular);
        await otro.SaveChangesAsync();
    }

    /// <summary>Ocurre con el primer guardado posterior a la aceptación ya en marcha: después de leer la conversación.</summary>
    private AlGuardarLoAceptado UnaVez(Func<Task> aviso)
    {
        var hecho = false;
        return new AlGuardarLoAceptado(ProveedorDe(Correo), (_, _) =>
        {
            if (hecho)
                return Task.CompletedTask;
            hecho = true;
            return aviso();
        });
    }

    /// <summary>Hace chocar los tres intentos que comparan la versión; el que no la compara ejecuta <paramref name="enElUltimo"/>.</summary>
    private AlGuardarLoAceptado ChocanLosQueComparan(Func<Task> choque, Func<Task>? enElUltimo = null)
    {
        var guardados = 0;
        return new AlGuardarLoAceptado(ProveedorDe(Correo), (_, _) =>
            ++guardados <= 3 ? choque() : enElUltimo?.Invoke() ?? Task.CompletedTask);
    }

    /// <summary>
    /// Como los reintentos de la base ante una confirmación sin respuesta: suelta lo rastreado y ejecuta otra vez la operación.
    /// </summary>
    private sealed class SeRepiteTrasConfirmarse(CaeManagerDbContext circuito) : ITransaccionDeComando
    {
        private readonly TransaccionDeComando _real = new(circuito);

        public int Confirmados { get; private set; }

        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            await UnaVezAsync();
            circuito.ChangeTracker.Clear();
            return await UnaVezAsync();

            async Task<Result> UnaVezAsync()
            {
                var resultado = await _real.EjecutarAsync(operacion, cancellationToken);
                Confirmados += resultado.EsExitoso ? 1 : 0;
                return resultado;
            }
        }

        public Task<Result> EjecutarConRecuperacionAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private async Task<Result<Guid>> EnviarNuevoAsync(
        CaeManagerDbContext circuito, IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos = null, Action<IServiceCollection>? ademas = null,
        CancellationToken cancellationToken = default) =>
        (Result<Guid>)await EnviarAceptadoAsync(
            new EnviarMensajeNuevoCommand(_buzonId, [Destinatario], "Documentación", Texto, Adjuntos: adjuntos), circuito, servicios =>
            {
                // La real: el último intento bloquea la conversación, y eso solo vale dentro de una transacción de verdad.
                servicios.AddSingleton<ITransaccionDeComando>(new TransaccionDeComando(circuito));
                ademas?.Invoke(servicios);
            }, cancellationToken);

    private async Task ConstaUnaVezAsync(Guid conversacionId)
    {
        ProveedorDe(Correo).Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        var mensaje = await lectura.Mensajes.SingleAsync(m => m.Direccion == DireccionMensaje.Saliente);
        mensaje.ConversacionId.Should().Be(conversacionId);
        mensaje.CuerpoHtml.Should().Be(Texto);
        mensaje.MensajeExternoId.Should().Be("borrador-1");
        var conversacion = await lectura.Conversaciones.SingleAsync(c => c.Id == conversacionId);
        conversacion.HiloExternoId.Should().Be(HiloDelMensajeNuevo);
        conversacion.FechaUltimoMensajeUtc.Should().BeOnOrAfter(mensaje.FechaUtc);
        (await lectura.ParticipantesConversacion.CountAsync(p => p.ConversacionId == conversacionId)).Should().Be(1);
    }

    private async Task NoConstaYSePuedeReconciliarAsync(CaeManagerDbContext circuito)
    {
        ProveedorDe(Correo).Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(0);
        circuito.ChangeTracker.HasChanges().Should().BeFalse("nada de lo preparado puede guardarse después");
        _trazas.Errores.Should().Contain(t =>
            t.Contains("Requiere reconciliación manual") && t.Contains(_buzonId.ToString()) && t.Contains("borrador-1") && t.Contains(HiloDelMensajeNuevo));
    }
}

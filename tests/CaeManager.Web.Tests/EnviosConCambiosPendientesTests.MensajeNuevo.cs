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
        resultado.Valor.Should().Be(existente ? _hiloId : Guid.Empty, "nadie puede enlazar una conversación que no se guardó");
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
        await using var circuito = await AbrirMensajeNuevoAsync(existente);
        ProveedorDe(Correo).AlAceptar = () => cuenta.CambiarAsync();

        var resultado = await EnviarNuevoAsync(circuito, ademas: servicios => servicios.AddSingleton<ICurrentUserService>(cuenta));

        resultado.EsExitoso.Should().BeTrue();
        await NoConstaYSePuedeReconciliarAsync(circuito);
    }

    [Fact]
    public async Task Si_todos_los_guardados_chocan_el_correo_nuevo_consta_sin_pisar_la_conversacion()
    {
        var choques = new ChocaSiempre(ProveedorDe(Correo), AsignarDesdeOtroCircuitoAsync);
        await using var circuito = await AbrirMensajeNuevoAsync(existente: true, choques);

        (await EnviarNuevoAsync(circuito)).EsExitoso.Should().BeTrue();

        await ConstaUnaVezAsync(_hiloId);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).EjecutivoAsignadoId.Should().Be(choques.Ejecutivos[^1]);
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

    private async Task<Result<Guid>> EnviarNuevoAsync(
        CaeManagerDbContext circuito, IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos = null, Action<IServiceCollection>? ademas = null,
        CancellationToken cancellationToken = default) =>
        (Result<Guid>)await EnviarAceptadoAsync(
            new EnviarMensajeNuevoCommand(_buzonId, [Destinatario], "Documentación", Texto, Adjuntos: adjuntos), circuito, ademas, cancellationToken);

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

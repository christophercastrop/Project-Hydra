using System.Data.Common;
using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Con el mensaje ya aceptado, los intentos de registro no lo duplican, no lo escriben con otra identidad, conservan la fecha
/// en la que salió y no dejan ni borran archivos sin saber si el mensaje consta.
/// </summary>
public partial class EnviosConCambiosPendientesTests
{
    private const string AlReleer = "entre comprobar que no consta y releer la conversación";
    private const string AlGuardarOtraVez = "entre releer la conversación y guardarla";

    public static TheoryData<string, string> ViasYConfirmacionesTardias
    {
        get
        {
            var casos = new TheoryData<string, string>();
            foreach (var via in new[] { Correo, CorreoDeVega, WhatsApp, Migracion, Recordatorio })
                foreach (var momento in new[] { AlReleer, AlGuardarOtraVez })
                    casos.Add(via, momento);
            return casos;
        }
    }

    /// <summary>El primer guardado da error y su confirmación llega después, con el reintento ya empezado.</summary>
    [Theory]
    [MemberData(nameof(ViasYConfirmacionesTardias))]
    public async Task Un_guardado_que_se_confirma_tarde_no_deja_dos_mensajes_ni_duplica_lo_que_lleva(string via, string momento)
    {
        var tardio = new ConfirmacionTardia(ProveedorDe(via), () => CrearContexto(_tenant), momento == AlGuardarOtraVez);
        await using var circuito = await AbrirAsync(via, tardio);
        var almacen = new AlmacenQueFalla(_tenant, "ninguno");
        var peticion = via == Correo ? new ResponderConversacionCommand(_hiloId, Texto, await VersionAsync(), [Pdf("uno.pdf")]) : Peticion(via);

        (await EnviarAceptadoAsync(peticion, circuito, servicios =>
        {
            servicios.AddSingleton<IFileStorageService>(almacen);
            if (momento == AlReleer)
                ConAviso(servicios, circuito).AlReleer = tardio.ConfirmarAsync;
        })).EsExitoso.Should().BeTrue();

        tardio.Confirmado.Should().BeTrue("control del instrumento: el primer guardado acabó en la base");
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await lectura.AdjuntosMensaje.CountAsync()).Should().Be(via == Correo ? 1 : 0);
        (await lectura.ParticipantesConversacion.CountAsync(p => p.ConversacionId == _hiloId)).Should().Be(via == Migracion ? 1 : 0);
        almacen.Eliminados.Should().Be(0, "el mensaje que consta los referencia");
        _trazas.Errores.Should().BeEmpty("el mensaje consta: no hay nada que reconciliar");
        circuito.ChangeTracker.HasChanges().Should().BeFalse();
    }

    /// <summary>Otra cuenta del mismo Tenant propietario ve la conversación igual: solo la identidad distingue de quién es la escritura.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Si_el_circuito_pasa_a_otra_cuenta_del_mismo_Tenant_no_se_escribe_con_ella_y_queda_una_traza(string via)
    {
        var cuenta = new CuentaDelCircuito();
        await using var circuito = await AbrirAsync(via);
        ProveedorDe(via).AlAceptar = () => cuenta.CambiarAsync();

        (await EnviarAceptadoAsync(Peticion(via), circuito, servicios => servicios.AddSingleton<ICurrentUserService>(cuenta)))
            .EsExitoso.Should().BeTrue("repetirlo lo enviaría otra vez");

        await NoConstaPorLaIdentidadAsync(circuito);
    }

    /// <summary>El cambio llega durante una lectura del propio registro, con la primera comprobación ya hecha.</summary>
    [Fact]
    public async Task Si_el_circuito_pasa_a_otra_cuenta_mientras_se_prepara_el_registro_tampoco_se_escribe()
    {
        var cuenta = new CuentaDelCircuito();
        await using var circuito = await AbrirAsync(Migracion);

        (await EnviarAceptadoAsync(Peticion(Migracion), circuito, servicios =>
        {
            servicios.AddSingleton<ICurrentUserService>(cuenta);
            servicios.AddSingleton<IResolucionParticipanteConversacionService>(new ResolucionConAviso(_ => cuenta.CambiarAsync()));
        })).EsExitoso.Should().BeTrue();

        await NoConstaPorLaIdentidadAsync(circuito);
    }

    [Fact]
    public async Task Si_el_circuito_pasa_a_otra_cuenta_mientras_se_almacenan_los_adjuntos_los_ya_almacenados_se_conservan()
    {
        var cuenta = new CuentaDelCircuito();
        await using var circuito = await AbrirAsync(Correo);
        var almacen = new AlmacenQueFalla(_tenant, "ninguno") { AlGuardar = cuenta.CambiarAsync };

        (await EnviarAceptadoAsync(new ResponderConversacionCommand(_hiloId, Texto, await VersionAsync(), [Pdf("uno.pdf"), Pdf("dos.pdf")]), circuito, servicios =>
        {
            servicios.AddSingleton<ICurrentUserService>(cuenta);
            servicios.AddSingleton<IFileStorageService>(almacen);
        })).EsExitoso.Should().BeTrue();

        almacen.Guardados.Should().Equal(["uno.pdf"], "el segundo ya se guardaría con la otra cuenta");
        almacen.Eliminados.Should().Be(0);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(0);
        _trazas.Errores.Should().Contain(t => t.Contains("se conservan sus 1 archivos"));
        _trazas.Todas.Should().NotContain(t => t.Contains("uno.pdf") || t.Contains("dos.pdf"));
    }

    [Fact]
    public async Task Un_entrante_que_llega_mientras_se_almacenan_los_adjuntos_queda_despues_del_mensaje_enviado()
    {
        await using var circuito = await AbrirAsync(Correo);
        var almacen = new AlmacenQueFalla(_tenant, "ninguno")
        {
            AlGuardar = async () =>
            {
                await Task.Delay(20);
                await using var entrada = CrearContexto(_tenant);
                var hilo = await entrada.Conversaciones.Include(c => c.Mensajes).SingleAsync(c => c.Id == _hiloId);
                hilo.AgregarMensaje(DireccionMensaje.Entrante, hilo.Canal, Destinatario, "Gracias", DateTime.UtcNow, "entrante-nuevo");
                await entrada.SaveChangesAsync();
            }
        };

        (await EnviarAceptadoAsync(new ResponderConversacionCommand(_hiloId, Texto, await VersionAsync(), [Pdf("uno.pdf")]), circuito,
            servicios => servicios.AddSingleton<IFileStorageService>(almacen))).EsExitoso.Should().BeTrue();

        await using var lectura = CrearContexto(_tenant);
        var enviado = await lectura.Mensajes.SingleAsync(m => m.ConversacionId == _hiloId && m.Direccion == DireccionMensaje.Saliente);
        var entrante = await lectura.Mensajes.SingleAsync(m => m.MensajeExternoId == "entrante-nuevo");
        enviado.FechaUtc.Should().BeBefore(entrante.FechaUtc, "salió antes de que llegara");
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).FechaUltimoMensajeUtc.Should().Be(entrante.FechaUtc);
    }

    /// <summary>
    /// Con un entrante de fecha futura, añadir el mensaje solo cambia la versión de la conversación. Dos personas seguidas cambian su
    /// Cliente empresarial mientras se busca de quién es la dirección, y de él depende la respuesta.
    /// </summary>
    [Fact]
    public async Task Migrar_identifica_al_destinatario_con_el_ultimo_Cliente_empresarial_aunque_cambie_dos_veces_seguidas()
    {
        await using var circuito = await AbrirAsync(Migracion);
        await using (var entrada = CrearContexto(_tenant))
        {
            var hilo = await entrada.Conversaciones.Include(c => c.Mensajes).SingleAsync(c => c.Id == _hiloId);
            // Lo escribe una automatización: no reabre la ventana de WhatsApp, que haría innecesaria la migración.
            hilo.AgregarMensaje(DireccionMensaje.Saliente, hilo.Canal, "+34600000001", "Con el reloj adelantado",
                DateTime.UtcNow.AddHours(2), "automatico-futuro", esAutomatico: true);
            await entrada.SaveChangesAsync();
        }

        Guid[] cambios = [Guid.NewGuid(), Guid.NewGuid()];
        var resolucion = new ResolucionConAviso(async llamada =>
        {
            if (llamada > cambios.Length)
                return;
            await using var otro = CrearContexto(_tenant);
            (await otro.Conversaciones.SingleAsync(c => c.Id == _hiloId)).AsignarCliente(cambios[llamada - 1]);
            await otro.SaveChangesAsync();
        });

        (await EnviarAceptadoAsync(Peticion(Migracion), circuito,
            servicios => servicios.AddSingleton<IResolucionParticipanteConversacionService>(resolucion))).EsExitoso.Should().BeTrue();

        resolucion.Llamadas.Should().Be(3);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Mensajes.CountAsync(m => m.ConversacionId == _hiloId && m.CuerpoHtml == Texto)).Should().Be(1);
        (await lectura.ParticipantesConversacion.SingleAsync(p => p.ConversacionId == _hiloId)).EntidadRelacionadaId.Should().Be(cambios[1]);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).ClienteId.Should().Be(cambios[1]);
    }

    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Si_todos_los_guardados_chocan_consta_el_mensaje_sin_pisar_la_conversacion(string via)
    {
        var choques = new ChocaSiempre(ProveedorDe(via), AsignarDesdeOtroCircuitoAsync);
        await using var circuito = await AbrirAsync(via, choques);

        (await EnviarAceptadoAsync(Peticion(via), circuito, servicios =>
            servicios.AddSingleton<IResolucionParticipanteConversacionService>(new ResolucionConAviso(_ => Task.CompletedTask))))
            .EsExitoso.Should().BeTrue();

        choques.Guardados.Should().Be(4, "tres comparan la versión y el último guarda solo el mensaje");
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        var hilo = await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId);
        hilo.EjecutivoAsignadoId.Should().Be(choques.Ejecutivos[^1], "el registro no pisa lo que guardó la otra persona");
        var enviado = await lectura.Mensajes.SingleAsync(m => m.ConversacionId == _hiloId && m.Direccion == DireccionMensaje.Saliente);
        hilo.FechaUltimoMensajeUtc.Should().Be(enviado.FechaUtc, "la bandeja filtra y ordena por ella");
        _trazas.Errores.Should().BeEmpty();
        _trazas.Todas.Should().ContainSingle(t => t.Contains("comprueba si su destinatario quedó identificado") && t.Contains(_hiloId.ToString()));
        circuito.ChangeTracker.HasChanges().Should().BeFalse();
        if (via == Migracion)
            (await lectura.ParticipantesConversacion.SingleAsync(p => p.ConversacionId == _hiloId)).TipoOrigen
                .Should().Be(TipoParticipanteOrigen.Desconocido, "sin comparar la versión no se sabe de qué Cliente empresarial es la conversación");
    }

    /// <summary>Con un nombre que no se puede registrar no sale nada: antes salía y el hilo quedaba sin ese archivo.</summary>
    [Fact]
    public async Task Un_adjunto_con_un_nombre_que_no_se_puede_guardar_no_se_envia_ni_se_almacena_ninguno()
    {
        await using var circuito = await AbrirAsync(Correo);
        var almacen = new AlmacenQueFalla(_tenant, "ninguno");
        var largo = new string('n', AdjuntoMensaje.LongitudMaximaNombreArchivo) + ".pdf";

        var resultado = await EnviarAceptadoAsync(
            new ResponderConversacionCommand(_hiloId, Texto, await VersionAsync(), [Pdf("uno.pdf"), Pdf(largo)]), circuito,
            servicios => servicios.AddSingleton<IFileStorageService>(almacen));

        resultado.Error.Codigo.Should().Be("Conversacion.AdjuntoNoRegistrable");
        ProveedorDe(Correo).Aceptados.Should().Be(0);
        almacen.Guardados.Should().BeEmpty();
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(0);
    }

    /// <summary>
    /// 23503 es un rechazo de la base: lo guardado se deshizo y los archivos no tienen quien los referencie. Sin código, el
    /// guardado pudo confirmarse, o confirmarse después: se conservan.
    /// </summary>
    [Theory]
    [InlineData("23503", 2, false)]
    [InlineData("23503", 2, true)]
    [InlineData(null, 0, false)]
    public async Task Solo_se_borran_los_archivos_si_se_confirma_que_ningun_mensaje_los_referencia(
        string? estadoSql, int eliminados, bool fallaAlEliminar)
    {
        var guardado = new FallaElRegistro(ProveedorDe(Correo), veces: int.MaxValue, estadoSql: estadoSql);
        await using var circuito = await AbrirAsync(Correo, guardado);
        var almacen = new AlmacenQueFalla(_tenant, "ninguno") { FallaAlEliminar = fallaAlEliminar };

        (await EnviarAceptadoAsync(new ResponderConversacionCommand(_hiloId, Texto, await VersionAsync(), [Pdf("uno.pdf"), Pdf("dos.pdf")]), circuito,
            servicios => servicios.AddSingleton<IFileStorageService>(almacen))).EsExitoso.Should().BeTrue();

        almacen.Eliminados.Should().Be(eliminados);
        _trazas.Errores.Should().Contain(t => t.Contains("no se pudo registrar localmente") && t.Contains(_hiloId.ToString()));
        if (estadoSql is null)
            _trazas.Errores.Should().Contain(t => t.Contains("se conservan sus 2 archivos"));
        else if (fallaAlEliminar)
            _trazas.Errores.Should().Contain(t => t.Contains("No se pudo confirmar el borrado de 2 archivos"));
        else
            _trazas.Errores.Should().ContainSingle();
        _trazas.Todas.Should().NotContain(t => t.Contains("uno.pdf") || t.Contains("dos.pdf"));
    }

    /// <summary>
    /// El identificador del proveedor es único en el Tenant, así que el mensaje no se puede guardar; antes, encontrar el otro lo
    /// daba por registrado y no quedaba rastro.
    /// </summary>
    [Theory]
    [InlineData(WhatsApp, true)]
    [InlineData(WhatsApp, false)]
    [InlineData(Migracion, true)]
    [InlineData(Migracion, false)]
    public async Task El_identificador_del_proveedor_en_otro_mensaje_no_da_por_registrado_el_enviado(string via, bool enLaMismaConversacion)
    {
        await using var circuito = await AbrirAsync(via);
        await using (var otro = CrearContexto(_tenant))
        {
            // El esquema de la prueba no crea los índices; en PostgreSQL este existe.
            await otro.Database.ExecuteSqlRawAsync("CREATE UNIQUE INDEX UX_Externo ON Mensajes (TenantId, MensajeExternoId)");
            var hiloId = enLaMismaConversacion ? _hiloId : _otroHiloId;
            var hilo = await otro.Conversaciones.Include(c => c.Mensajes).SingleAsync(c => c.Id == hiloId);
            hilo.AgregarMensaje(
                enLaMismaConversacion ? DireccionMensaje.Entrante : DireccionMensaje.Saliente,
                via == WhatsApp ? CanalConversacion.WhatsApp : CanalConversacion.Correo, "+34600000000", "Otro mensaje",
                DateTime.UtcNow.AddHours(-40), via == WhatsApp ? "wamid.enviado" : "borrador-1");
            await otro.SaveChangesAsync();
        }

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue();

        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(0);
        _trazas.Errores.Should().ContainSingle().Which.Should().Contain("Requiere reconciliación manual").And.Contain(_hiloId.ToString());
    }

    /// <summary>
    /// Vincular una conversación que ya estaba Cerrada le quita los mensajes y renueva su versión: el primer guardado choca y el
    /// siguiente registra el mensaje aceptado una sola vez, en la de destino.
    /// </summary>
    [Theory]
    [InlineData(WhatsApp)]
    [InlineData(Migracion)]
    public async Task Si_se_vincula_a_otra_una_conversacion_ya_cerrada_el_mensaje_tambien_queda_en_la_de_destino(string via)
    {
        var guardado = new FallaElRegistro(ProveedorDe(via), veces: 0);
        await using var circuito = await AbrirAsync(via, guardado);
        await using (var otro = CrearContexto(_tenant))
        {
            (await otro.Conversaciones.SingleAsync(c => c.Id == _hiloId)).CambiarEstado(EstadoConversacion.Cerrada).EsExitoso.Should().BeTrue();
            await otro.SaveChangesAsync();
        }

        ProveedorDe(via).AlAceptar = () => VincularAsync(_hiloId, _otroHiloId);

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue();

        guardado.Intentos.Should().Be(2, "el primer guardado choca con la vinculación y el segundo lo registra");
        await SoloConstaEnAsync(_otroHiloId);
        _trazas.Todas.Should().NotContain(t => t.Contains("se vinculó a otra"));
    }

    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Si_no_se_puede_comprobar_si_se_vinculo_el_mensaje_no_se_registra_otra_vez(string via)
    {
        var guardado = new FallaElRegistro(ProveedorDe(via), veces: 0);
        await using var circuito = await AbrirAsync(via, guardado);

        (await EnviarAceptadoAsync(Peticion(via), circuito, servicios =>
            ConAviso(servicios, circuito).AlLeerElAncla = () =>
            {
                if (ProveedorDe(via).Aceptados > 0)
                    throw new InvalidOperationException($"No se pudo leer la conversación de {Destinatario}.");
            })).EsExitoso.Should().BeTrue();

        guardado.Intentos.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        _trazas.Errores.Should().BeEmpty();
        _trazas.Todas.Should().NotContain(t => t.Contains(Destinatario));
    }

    /// <summary>Ni el de la pantalla, que se cancela al salir de ella, ni ninguno: con la base caída retendría el circuito minutos.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task El_registro_tiene_su_propio_plazo(string via)
    {
        var plazos = new PlazoDelGuardado(ProveedorDe(via));
        await using var circuito = await AbrirAsync(via, plazos);
        using var pantalla = new CancellationTokenSource();

        (await EnviarAceptadoAsync(Peticion(via), circuito, cancellationToken: pantalla.Token)).EsExitoso.Should().BeTrue();

        var plazo = plazos.Recibidos.Should().ContainSingle().Subject;
        plazo.CanBeCanceled.Should().BeTrue();
        plazo.Should().NotBe(pantalla.Token);
    }

    private static AdjuntoParaEnviarDto Pdf(string nombre) => new(nombre, "application/pdf", [1, 2, 3]);

    private async Task NoConstaPorLaIdentidadAsync(CaeManagerDbContext circuito)
    {
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(0);
        (await lectura.ParticipantesConversacion.CountAsync(p => p.ConversacionId == _hiloId)).Should().Be(0);
        circuito.ChangeTracker.HasChanges().Should().BeFalse("lo que se preparó no puede guardarse después con la otra cuenta");
        _trazas.Errores.Should().ContainSingle().Which.Should().Contain("Requiere reconciliación manual").And.Contain(_hiloId.ToString());
    }

    private static RepositorioConAviso ConAviso(IServiceCollection servicios, CaeManagerDbContext circuito)
    {
        var repositorio = DispatchProxy.Create<IConversacionRepository, RepositorioConAviso>();
        servicios.AddSingleton(repositorio);
        var aviso = (RepositorioConAviso)(object)repositorio;
        aviso.Real = new ConversacionRepository(circuito);
        return aviso;
    }

    /// <summary>El repositorio real, con algo que pasa justo antes de una de sus lecturas.</summary>
    public class RepositorioConAviso : DispatchProxy
    {
        public IConversacionRepository Real { get; set; } = null!;

        /// <summary>Antes de la relectura del registro: la puerta del envío lee con otro método.</summary>
        public Func<Task>? AlReleer { get; set; }

        public Action? AlLeerElAncla { get; set; }

        public Action? AlAdelantarLaFecha { get; set; }

        /// <summary>Antes de buscar la conversación del hilo que devolvió el proveedor.</summary>
        public Action? AlBuscarElHilo { get; set; }

        /// <summary>Entre comprobar de quién es el hilo y bloquearlo.</summary>
        public Func<Task>? AlBloquear { get; set; }

        /// <summary>Antes de bloquear por su Id la conversación de la que salió el mensaje o la que se quedó con los suyos.</summary>
        public Func<Guid, Task>? AlBloquearPorId { get; set; }

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos)
        {
            if (metodo!.Name == nameof(IConversacionRepository.ObtenerPorIdAsync) && AlReleer is not null)
                return ReleerAsync((Guid)argumentos![0]!);
            if (metodo.Name == nameof(IConversacionRepository.ObtenerAnclaGuardadaAsync))
                AlLeerElAncla?.Invoke();
            if (metodo.Name == nameof(IConversacionRepository.AdelantarFechaUltimoMensajeAsync))
                AlAdelantarLaFecha?.Invoke();
            if (metodo.Name == nameof(IConversacionRepository.ObtenerPorHiloExternoAsync))
                AlBuscarElHilo?.Invoke();
            if (metodo.Name == nameof(IConversacionRepository.BloquearSiConservaTitularAsync) && AlBloquear is not null)
                return BloquearAsync((Conversacion)argumentos![0]!, (CancellationToken)argumentos[1]!);
            if (metodo.Name == nameof(IConversacionRepository.BloquearYRenovarVersionAsync) && AlBloquearPorId is not null)
                return BloquearPorIdAsync((Guid)argumentos![0]!, (CancellationToken)argumentos[1]!);
            return metodo.Invoke(Real, BindingFlags.DoNotWrapExceptions, null, argumentos, null);
        }

        private async Task<bool> BloquearAsync(Conversacion conversacion, CancellationToken cancellationToken)
        {
            await AlBloquear!();
            return await Real.BloquearSiConservaTitularAsync(conversacion, cancellationToken);
        }

        private async Task<bool> BloquearPorIdAsync(Guid id, CancellationToken cancellationToken)
        {
            await AlBloquearPorId!(id);
            return await Real.BloquearYRenovarVersionAsync(id, cancellationToken);
        }

        private async Task<Conversacion?> ReleerAsync(Guid id)
        {
            await AlReleer!();
            return await Real.ObtenerPorIdAsync(id);
        }
    }

    /// <summary>
    /// El primer guardado tras la aceptación falla sin escribir; lo que iba a guardar se confirma después, igual y con los
    /// mismos identificadores: al llamar a <see cref="ConfirmarAsync"/> o, si se pide, justo antes del guardado siguiente.
    /// </summary>
    private sealed class ConfirmacionTardia(Proveedor proveedor, Func<CaeManagerDbContext> abrir, bool alGuardarOtraVez) : SaveChangesInterceptor
    {
        private List<object>? _porConfirmar;
        private bool _haFallado;

        public bool Confirmado { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (proveedor.Aceptados == 0)
                return result;
            if (!_haFallado)
            {
                _haFallado = true;
                // El adjunto y el participante nuevos llegan aquí como Modified con el Tenant original vacío: los reclasifica
                // como inserción TenantSelladoInterceptor, que va después.
                _porConfirmar = [.. eventData.Context!.ChangeTracker.Entries<EntidadConTenant>()
                    .Where(e => e.Entity is Mensaje or AdjuntoMensaje or ParticipanteConversacion)
                    .Where(e => e.State == EntityState.Added || (e.State == EntityState.Modified && e.Property(x => x.TenantId).OriginalValue == Guid.Empty))
                    .Select(e => e.CurrentValues.ToObject())];
                throw new DbUpdateException("Se cortó la conexión al confirmar.");
            }

            if (alGuardarOtraVez)
                await ConfirmarAsync();
            return result;
        }

        public async Task ConfirmarAsync()
        {
            if (_porConfirmar is not { Count: > 0 } pendiente)
                return;
            _porConfirmar = null;
            await using var contexto = abrir();
            contexto.AddRange(pendiente);
            await contexto.SaveChangesAsync();
            Confirmado = true;
        }
    }

    /// <summary>
    /// Otra persona guarda la conversación justo antes de cada guardado posterior a la aceptación que compara su versión. El último
    /// la tiene bloqueada: en PostgreSQL esa persona esperaría (<c>BloqueoDelTitularDeLaConversacionTests</c>) y SQLite no la deja
    /// escribir.
    /// </summary>
    private sealed class ChocaSiempre(Proveedor proveedor, Func<Guid, Task> asignar) : SaveChangesInterceptor
    {
        public int Guardados { get; private set; }

        public List<Guid> Ejecutivos { get; } = [];

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (proveedor.Aceptados > 0 && ++Guardados <= 3)
            {
                Ejecutivos.Add(Guid.NewGuid());
                await asignar(Ejecutivos[^1]);
            }

            return result;
        }
    }

    private sealed class PlazoDelGuardado(Proveedor proveedor) : SaveChangesInterceptor
    {
        public List<CancellationToken> Recibidos { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (proveedor.Aceptados > 0)
                Recibidos.Add(cancellationToken);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Como PostgreSQL, da el código del error; la excepción de SQLite no lo trae.</summary>
    private sealed class RechazoDeLaBase(string estadoSql) : DbException
    {
        public override string SqlState => estadoSql;
    }

    /// <summary>Identifica la dirección con el Cliente empresarial que recibe.</summary>
    private sealed class ResolucionConAviso(Func<int, Task> alResolver) : IResolucionParticipanteConversacionService
    {
        public int Llamadas { get; private set; }

        public async Task<(TipoParticipanteOrigen TipoOrigen, Guid? EntidadRelacionadaId)> ResolverAsync(
            string email, Guid? clienteId, CancellationToken cancellationToken = default)
        {
            await alResolver(++Llamadas);
            return (TipoParticipanteOrigen.Empresa, clienteId);
        }
    }

    /// <summary>La cuenta con la que está abierto el circuito, que puede cambiar por otra del mismo Tenant propietario.</summary>
    private sealed class CuentaDelCircuito : ICurrentUserService
    {
        private Guid _id = Guid.NewGuid();

        public Task CambiarAsync()
        {
            _id = Guid.NewGuid();
            return Task.CompletedTask;
        }

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(_id);

        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");

        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("GestorCae");

        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(null);

        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }
}

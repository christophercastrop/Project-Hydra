using System.Text.Json.Serialization;
using CaeManager.Application.Common;
using CaeManager.Application.Marco.Queries.ObtenerContextoMarco;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Components.Layout;

/// <summary>
/// El contexto del marco (<see cref="ObtenerContextoMarcoQuery"/>) de UN ámbito de DI —la petición HTTP del
/// prerenderizado o el circuito—, compartido por todos los componentes del marco: NavMenu, MenuUsuario,
/// SelectorClienteActivo y MigasPagina lo piden aquí en vez de despachar cada uno sus Queries.
///
/// <para>
/// <b>Un despacho por ámbito.</b> La primera petición lanza la Query y las demás esperan la misma tarea, también
/// las simultáneas (los islotes del circuito se inicializan a la vez). Caduca a los <see cref="MemoPorContexto.Caducidad"/>
/// segundos contados desde que empezó su lectura, y se descarta antes y después de cada Command porque se registra
/// también como <see cref="IMemoPorContexto"/> (<c>InvalidacionAlcanceBehavior</c>). Las Queries que compone tienen sus
/// propios memos del ámbito, así que lo que sirve puede tener hasta dos caducidades de antigüedad, igual que el estado
/// persistido que tenían antes el selector y las migas; lo acota además la caducidad del alcance de la cartera, y nada
/// de esto autoriza. Una tarea que falla no se queda, ni un contexto degradado (alguna parte de presentación se
/// toleró con su valor sin oferta, <see cref="ContextoMarcoDto.Degradado"/>): se entrega a quien lo esperaba, no se
/// guarda ni se persiste, y la siguiente petición vuelve a leer.
/// </para>
///
/// <para>
/// <b>Del prerenderizado al circuito.</b> Lo leído en el prerenderizado se persiste con
/// <see cref="PersistentComponentState"/> (cifrado con Data Protection, como el resto del estado persistido) y el
/// circuito lo toma en vez de volver a leerlo, con el mismo criterio que tenían el selector y las migas: el mismo
/// contexto exacto (<see cref="ClaveContextoMemo"/> más el Tenant beneficiario y la Asignación de Operación
/// seleccionados), una edad dentro de la caducidad, una cartera pequeña y un tamaño serializado acotado (el estado
/// vuelve en el mensaje de arranque del circuito, junto al del resto de componentes y a sus descriptores). Un Command
/// en el ámbito antes de la primera lectura también descarta lo persistido: pudo leerse antes de la escritura.
/// </para>
///
/// <para>
/// <b>Sin reutilización.</b> Sin usuario o sin Tenant de origen (no hay clave), con la lente de demo o la vista previa
/// de vocabulario activas (no entran en la clave: la lista es un recorte de la real) y con una Sesión Privilegiada
/// seleccionada (el Actor de Plataforma TALVEG no comparte nada con otro ámbito), cada petición despacha la Query
/// y nada se persiste. Las lecturas que fallan cerradas no pasan por aquí (ver <see cref="ObtenerContextoMarcoQuery"/>).
/// </para>
///
/// <para>
/// <b>La lista por papel del selector</b> (<see cref="ObtenerListaPorPapelAsync"/>, R-22). La forma
/// <see cref="ObtenerClientesAutorizadosQuery.PorPapel"/> no entra en el contexto del marco (la piden solo el selector, y
/// en los ámbitos sin reutilización cada componente del marco la pagaría), pero sigue sus mismas reglas: la misma
/// clave exacta, la misma caducidad, el mismo descarte con cada Command y el mismo viaje al circuito, con su propia
/// clave de persistencia y dentro del mismo tope de bytes que el contexto del marco (los dos juntos no pasan de
/// <see cref="MaximoBytesPersistidos"/>; si no cabe, el circuito vuelve a leerla, como antes). Sin esto, el circuito
/// tomaba el contexto del marco del prerenderizado y aun así releía la lista entera para el papel.
/// </para>
///
/// Lo que devuelve no autoriza nada: decide qué se ofrece; los endpoints, los Commands y RLS deciden con el dato
/// vigente (OWASP ASVS 4.0.3 V4.1.1). Por eso es una <see cref="IMemoDePresentacion"/>: una Query que descarta las memorias
/// de permisos no la toca. Si lo hiciera, la siguiente petición del marco volvería a leerlo entero y el circuito perdería lo
/// persistido en el prerenderizado.
/// </summary>
public sealed class ContextoMarcoDelAmbito : IMemoDePresentacion, IDisposable
{
    /// <summary>Clave del estado persistido (pública para los tests: sin InternalsVisibleTo en CaeManager.Web).</summary>
    public const string ClavePersistencia = "layout-contexto-marco-v1";

    /// <summary>Clave del estado persistido de la lista por papel del selector.</summary>
    public const string ClavePersistenciaPorPapel = "layout-lista-por-papel-v1";

    /// <summary>Tope de Tenants beneficiarios que se persisten para el circuito; con más, el circuito vuelve a leer.</summary>
    public const int MaximoEmpresasPersistidas = 25;

    /// <summary>
    /// Tope del estado serializado, con las listas ya comprimidas (<see cref="JsonComprimido{T}"/>) y antes de cifrarlo. El
    /// número de Tenants beneficiarios no lo acota solo: también cuentan los nombres, los logos y el orden del menú, que
    /// admite listas largas. Por encima, el circuito vuelve a leer.
    /// <para>
    /// No es el tamaño que viaja. Cada valor va en base64 dentro de un JSON que se cifra y se vuelve a pasar a base64, así
    /// que ocupa unas 1,8 veces esto en el mensaje de arranque, el mismo que lleva los descriptores de todos los
    /// componentes raíz de la página (unos 20 KB con el marco completo) y que el hub corta en
    /// <c>OpcionesCircuitosBlazor.TamanoMaximoMensajeRecibido</c> (32 KB). Pasarse no degrada: el servidor cierra la
    /// conexión y la página no llega a pintarse. Lo miden <c>MensajeDeArranqueDelCircuitoTests</c> y
    /// <c>ArranqueDelCircuitoE2ETests</c>.
    /// </para>
    /// </summary>
    public const int MaximoBytesPersistidos = 2 * 1024;

    /// <summary>
    /// Todo lo que tiene que coincidir para reutilizar lo leído: la clave de los memos y la selección entera (Tenant
    /// beneficiario y Asignación de Operación por la que se abrió: el mismo usuario puede tener varias sobre un Tenant).
    /// </summary>
    public sealed record ContextoLectura(ClaveContextoMemo Clave, Guid? Seleccionado, Guid? AsignacionSeleccionada = null);

    /// <summary>Lo que el prerenderizado deja al circuito.</summary>
    public sealed record ContextoPersistido(
        ContextoLectura Contexto, DateTimeOffset Creado,
        [property: JsonConverter(typeof(JsonComprimido<ContextoMarcoDto>))] ContextoMarcoDto Marco);

    /// <summary>Lo que el prerenderizado deja al circuito de la lista por papel.</summary>
    public sealed record ListaPorPapelPersistida(
        ContextoLectura Contexto, DateTimeOffset Creado,
        [property: JsonConverter(typeof(JsonComprimido<IReadOnlyList<ClienteAutorizadoDto>>))] IReadOnlyList<ClienteAutorizadoDto> Lista);

    /// <summary>
    /// Restaurada: se tomó del prerenderizado y no se reenvía. La suscripción al guardado es una para las dos lecturas
    /// y puede nacer de la otra, así que ya no basta con que nazca de una lectura propia.
    /// </summary>
    private sealed record Entrada(ContextoLectura Contexto, DateTimeOffset Creado, Task<ContextoMarcoDto> Tarea, bool Restaurada = false);

    private sealed record EntradaPorPapel(
        ContextoLectura Contexto, DateTimeOffset Creado, Task<IReadOnlyList<ClienteAutorizadoDto>> Tarea, bool Restaurada);

    private readonly IMediator _mediador;
    private readonly IServiceProvider _servicios;
    private readonly TimeProvider _reloj;
    private readonly PersistentComponentState? _estadoPersistente;
    private PersistingComponentStateSubscription? _suscripcion;
    private readonly object _cerrojo = new();
    private Entrada? _entrada;
    private bool _restauracionIntentada;
    private EntradaPorPapel? _porPapel;
    private bool _restauracionPorPapelIntentada;

    public ContextoMarcoDelAmbito(IMediator mediador, IServiceProvider servicios)
    {
        _mediador = mediador;
        _servicios = servicios;
        _reloj = servicios.GetService<TimeProvider>() ?? TimeProvider.System;
        // Opcional: un host sin componentes interactivos (o un test) no lo registra, y entonces solo se memoiza en el ámbito.
        _estadoPersistente = servicios.GetService<PersistentComponentState>();
    }

    /// <summary>El contexto del marco del ámbito actual.</summary>
    public async Task<ContextoMarcoDto> ObtenerAsync(CancellationToken cancellationToken = default)
    {
        var contexto = await ResolverContextoAsync();
        if (contexto is null)
            return await _mediador.Send(new ObtenerContextoMarcoQuery(), cancellationToken);

        Task<ContextoMarcoDto> tarea;
        TaskCompletionSource<ContextoMarcoDto>? propia = null;
        lock (_cerrojo)
        {
            var ahora = _reloj.GetUtcNow();
            if (_entrada is { } entrada && entrada.Contexto == contexto && Vigente(entrada.Creado, ahora))
                tarea = entrada.Tarea;
            else if (Restaurar(contexto, ahora) is { } restaurada)
            {
                _entrada = restaurada;
                tarea = restaurada.Tarea;
            }
            else
            {
                // La entrada se guarda antes de despachar, para que las peticiones simultáneas esperen esta lectura; el
                // despacho va fuera del cerrojo, que no debe cubrir el pipeline de MediatR.
                propia = new TaskCompletionSource<ContextoMarcoDto>(TaskCreationOptions.RunContinuationsAsynchronously);
                tarea = propia.Task;
                _entrada = new Entrada(contexto, ahora, tarea);
                SuscribirPersistencia();
            }
        }
        if (propia is not null)
            _ = LeerAsync(propia);

        try
        {
            return await tarea.WaitAsync(cancellationToken);
        }
        catch when (tarea.IsFaulted || tarea.IsCanceled)
        {
            lock (_cerrojo)
            {
                if (ReferenceEquals(_entrada?.Tarea, tarea)) _entrada = null;
            }
            throw;
        }
    }

    /// <summary>
    /// La lista de <see cref="ObtenerClientesAutorizadosQuery.PorPapel"/> del ámbito actual (la del selector de papel),
    /// con las mismas reglas de reutilización que <see cref="ObtenerAsync"/>: misma clave exacta, misma caducidad,
    /// descarte con cada Command y viaje al circuito. Sin clave segura, despacha cada vez, como antes.
    /// </summary>
    public async Task<IReadOnlyList<ClienteAutorizadoDto>> ObtenerListaPorPapelAsync(CancellationToken cancellationToken = default)
    {
        var contexto = await ResolverContextoAsync();
        if (contexto is null)
            return await _mediador.Send(new ObtenerClientesAutorizadosQuery { PorPapel = true }, cancellationToken);

        Task<IReadOnlyList<ClienteAutorizadoDto>> tarea;
        TaskCompletionSource<IReadOnlyList<ClienteAutorizadoDto>>? propia = null;
        lock (_cerrojo)
        {
            var ahora = _reloj.GetUtcNow();
            if (_porPapel is { } entrada && entrada.Contexto == contexto && Vigente(entrada.Creado, ahora))
                tarea = entrada.Tarea;
            else if (RestaurarPorPapel(contexto, ahora) is { } restaurada)
            {
                _porPapel = restaurada;
                tarea = restaurada.Tarea;
            }
            else
            {
                // Como en ObtenerAsync: la entrada antes del despacho, y el despacho fuera del cerrojo.
                propia = new TaskCompletionSource<IReadOnlyList<ClienteAutorizadoDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
                tarea = propia.Task;
                _porPapel = new EntradaPorPapel(contexto, ahora, tarea, Restaurada: false);
                SuscribirPersistencia();
            }
        }
        if (propia is not null)
            _ = LeerPorPapelAsync(propia);

        try
        {
            return await tarea.WaitAsync(cancellationToken);
        }
        catch when (tarea.IsFaulted || tarea.IsCanceled)
        {
            lock (_cerrojo)
            {
                if (ReferenceEquals(_porPapel?.Tarea, tarea)) _porPapel = null;
            }
            throw;
        }
    }

    /// <summary>Lo descarta todo. Lo llama <c>InvalidacionAlcanceBehavior</c> antes y después de cada Command.</summary>
    public void Invalidar()
    {
        // Una lectura en vuelo se entrega a quien ya la esperaba, pero no se guarda: pudo leerse antes de la escritura.
        // Por lo mismo, lo que dejó el prerenderizado y aún no se tomó ya no se toma.
        lock (_cerrojo)
        {
            _entrada = null;
            _restauracionIntentada = true;
            _porPapel = null;
            _restauracionPorPapelIntentada = true;
        }
    }

    public void Dispose() => _suscripcion?.Dispose();

    /// <summary>
    /// El despacho compartido, en el flujo de quien lo empieza. Sin el token de quien llama: la lectura la esperan
    /// varios componentes y no puede cancelarla uno solo; quien se cansa de esperar se va con su propio token.
    /// </summary>
    private async Task LeerAsync(TaskCompletionSource<ContextoMarcoDto> propia)
    {
        try
        {
            var marco = await _mediador.Send(new ObtenerContextoMarcoQuery(), CancellationToken.None);
            // Degradado: se entrega a quien ya espera, pero se suelta antes de completarse, para que nadie más lo tome
            // del ámbito ni lo persista al circuito (la persistencia solo mira la entrada guardada).
            if (marco.Degradado)
                lock (_cerrojo)
                {
                    if (ReferenceEquals(_entrada?.Tarea, propia.Task)) _entrada = null;
                }
            propia.TrySetResult(marco);
        }
        catch (OperationCanceledException cancelacion)
        {
            propia.TrySetCanceled(cancelacion.CancellationToken);
        }
        catch (Exception excepcion)
        {
            propia.TrySetException(excepcion);
        }
    }

    /// <summary>El despacho compartido de la lista por papel; sin token de quien llama, como <see cref="LeerAsync"/>.</summary>
    private async Task LeerPorPapelAsync(TaskCompletionSource<IReadOnlyList<ClienteAutorizadoDto>> propia)
    {
        try
        {
            propia.TrySetResult(await _mediador.Send(
                new ObtenerClientesAutorizadosQuery { PorPapel = true }, CancellationToken.None));
        }
        catch (OperationCanceledException cancelacion)
        {
            propia.TrySetCanceled(cancelacion.CancellationToken);
        }
        catch (Exception excepcion)
        {
            propia.TrySetException(excepcion);
        }
    }

    /// <summary>Lo que dejó el prerenderizado de la lista por papel, con el mismo criterio que <see cref="Restaurar"/>.</summary>
    private EntradaPorPapel? RestaurarPorPapel(ContextoLectura contexto, DateTimeOffset ahora)
    {
        if (_restauracionPorPapelIntentada || _estadoPersistente is null) return null;
        _restauracionPorPapelIntentada = true;
        try
        {
            return _estadoPersistente.TryTakeFromJson<ListaPorPapelPersistida>(ClavePersistenciaPorPapel, out var anterior)
                && anterior is not null && anterior.Contexto == contexto && Vigente(anterior.Creado, ahora)
                && anterior.Lista is not null
                ? new EntradaPorPapel(contexto, anterior.Creado, Task.FromResult(anterior.Lista), Restaurada: true)
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private bool Vigente(DateTimeOffset creado, DateTimeOffset ahora) =>
        ahora - creado is var edad && edad >= TimeSpan.Zero && edad < MemoPorContexto.Caducidad;

    /// <summary>
    /// Lo que dejó el prerenderizado, una sola vez por ámbito (<c>TryTakeFromJson</c> lo consume), si es del mismo
    /// contexto exacto y sigue dentro de la caducidad. Un estado ilegible se ignora y se lee.
    /// </summary>
    private Entrada? Restaurar(ContextoLectura contexto, DateTimeOffset ahora)
    {
        if (_restauracionIntentada || _estadoPersistente is null) return null;
        _restauracionIntentada = true;
        try
        {
            return _estadoPersistente.TryTakeFromJson<ContextoPersistido>(ClavePersistencia, out var anterior)
                && anterior is not null && anterior.Contexto == contexto && Vigente(anterior.Creado, ahora)
                && anterior.Marco.ClientesAutorizados is not null && !anterior.Marco.Degradado
                ? new Entrada(contexto, anterior.Creado, Task.FromResult(anterior.Marco), Restaurada: true)
                : null;
        }
        catch (Exception)
        {
            // Ilegible o incompleto (p. ej. sin «Marco»): se lee, como en AceptacionTerminosGate.
            return null;
        }
    }

    /// <summary>
    /// Se suscribe al guardado del estado la primera vez que este ámbito lee, y no al construirse: el servicio también
    /// se crea en ámbitos sin componentes (cualquier Command lo resuelve como <see cref="IMemoPorContexto"/>). Con modo
    /// explícito porque quien registra no es un componente y el estado solo sirve a los islotes del circuito. Si el
    /// guardado ya está en curso no se admite registrar: se queda sin persistir y el circuito vuelve a leer.
    /// </summary>
    private void SuscribirPersistencia()
    {
        if (_suscripcion is not null || _estadoPersistente is null) return;
        try
        {
            _suscripcion = _estadoPersistente.RegisterOnPersisting(PersistirAsync, RenderMode.InteractiveServer);
        }
        catch (InvalidOperationException)
        {
            // Sin persistencia: solo cuesta una lectura más en el circuito.
        }
    }

    private Task PersistirAsync()
    {
        // Todo bajo el cerrojo: un Command (Invalidar) no puede colarse entre la comprobación y el guardado, y lo que se
        // guarda es lo vigente en el ámbito en ese momento.
        lock (_cerrojo)
            PersistirVigente(_entrada, _porPapel);
        return Task.CompletedTask;
    }

    private void PersistirVigente(Entrada? entrada, EntradaPorPapel? porPapel)
    {
        // Solo lo leído en este ámbito y ya terminado bien; lo restaurado no se reenvía. Un contexto degradado se
        // suelta antes de completarse (LeerAsync), pero la entrada pudo tomarse aún en vuelo: por eso se mira aquí.
        var bytesUsados = 0;
        if (entrada is { Restaurada: false, Tarea.IsCompletedSuccessfully: true } leida
            && !leida.Tarea.Result.Degradado
            && leida.Tarea.Result.ClientesAutorizados.Count <= MaximoEmpresasPersistidas)
        {
            var persistido = new ContextoPersistido(leida.Contexto, leida.Creado, leida.Tarea.Result);
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(persistido).Length;
            if (bytes <= MaximoBytesPersistidos)
            {
                _estadoPersistente!.PersistAsJson(ClavePersistencia, persistido);
                bytesUsados = bytes;
            }
        }

        // La lista por papel, en lo que deje libre el contexto del marco: los dos juntos no pasan del tope.
        if (porPapel is { Restaurada: false, Tarea.IsCompletedSuccessfully: true } lista
            && lista.Tarea.Result.Select(c => c.TenantId).Distinct().Count() <= MaximoEmpresasPersistidas)
        {
            var persistida = new ListaPorPapelPersistida(lista.Contexto, lista.Creado, lista.Tarea.Result);
            if (bytesUsados + System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(persistida).Length <= MaximoBytesPersistidos)
                _estadoPersistente!.PersistAsJson(ClavePersistenciaPorPapel, persistida);
        }
    }

    /// <summary>
    /// La clave de lectura, o <c>null</c> cuando no se reutiliza nada (ver el comentario de la clase). Todo sale de
    /// claims, cookies y el <c>AsyncLocal</c> del ámbito explícito, salvo la lente de demo, que la cachea su servicio.
    /// </summary>
    private async Task<ContextoLectura?> ResolverContextoAsync()
    {
        var seleccion = _servicios.GetService<IClienteActivoSeleccionado>();
        // Sesión Privilegiada por cualquiera de sus dos coordenadas: el Actor de Plataforma TALVEG no comparte lectura.
        if (_servicios.GetService<CaeManager.Application.Plataforma.ICoordenadaSesionPrivilegiada>() is { HaySeleccionada: true }
            || seleccion?.SesionPrivilegiadaIdSeleccionada is not null)
            return null;
        if (_servicios.GetService<CaeManager.Application.Tenants.IVistaVocabularioPreviewService>()?.PerfilForzado is not null)
            return null;
        if (_servicios.GetService<CaeManager.Application.VistaDemo.IVistaDemoActual>() is { } vistaDemo
            && await vistaDemo.ObtenerEfectivaAsync() is not null)
            return null;
        if (_servicios.GetService<ICurrentUserService>() is not { } usuario
            || _servicios.GetService<ITenantActual>() is not { } tenant
            || await ClaveContextoMemo.ResolverAsync(usuario, tenant) is not { } clave)
            return null;

        return new ContextoLectura(clave, seleccion?.TenantIdSeleccionado, seleccion?.AsignacionOperacionIdSeleccionada);
    }
}

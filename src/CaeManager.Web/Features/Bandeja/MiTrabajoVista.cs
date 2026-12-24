using System.Globalization;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;
using CaeManager.Application.Bandeja.Queries.ObtenerMiTrabajoAgregado;
using CaeManager.Web.Features.Bandeja.Recursos;

namespace CaeManager.Web.Features.Bandeja;

public enum SeveridadMiTrabajo { Bloqueo, Actuacion, Proximo, Seguimiento }

public enum AgruparMiTrabajo { Tenant, Severidad }

public enum OrdenMiTrabajo { Prioridad, Cliente }

/// <summary>
/// Chips de la maqueta «Mi trabajo» (export 10-18), en su orden. Se derivan del Tipo y la severidad del ítem que la
/// Query agregada ya devuelve; <see cref="Gestiones"/> no tiene fuente en esta Query y siempre cuenta cero.
/// </summary>
public enum TipoTareaMiTrabajo { Vencidos, Faltantes, Visitas, BloqueaCentro, RevisionIa, Detecciones, Gestiones }

/// <summary>
/// Una fila de la cola agregada. El Tenant propietario viaja aparte del ítem
/// porque <see cref="ItemBandejaDto"/> no lo lleva: nunca se deduce de
/// <c>EmpresaId</c>/<c>ClienteId</c> (contrato Gen2 § 7, regla dura).
/// </summary>
public sealed record FilaMiTrabajo(Guid TenantId, string TenantNombre, int OrdenTenant, SeveridadMiTrabajo Severidad, ItemBandejaDto Item);

public sealed record FiltroMiTrabajo(
    SeveridadMiTrabajo? Severidad = null,
    Guid? TenantId = null,
    string Busqueda = "",
    AgruparMiTrabajo Agrupar = AgruparMiTrabajo.Tenant,
    OrdenMiTrabajo Orden = OrdenMiTrabajo.Prioridad,
    IReadOnlySet<string>? Abiertos = null,
    IReadOnlySet<Guid>? TenantsAbiertos = null,
    IReadOnlySet<SeveridadMiTrabajo>? SeveridadesAbiertas = null,
    TipoTareaMiTrabajo? Tipo = null);

/// <param name="Clave">TenantId en modo Tenant; nombre de la severidad en modo Severidad.</param>
/// <param name="Plegado">La cabecera del grupo (Tenant, o severidad en modo Severidad) está plegada. Solo se despliega si está en <see cref="FiltroMiTrabajo.TenantsAbiertos"/> / <see cref="FiltroMiTrabajo.SeveridadesAbiertas"/> (el primer grupo al terminar la carga, como la maqueta, o los que el Gestor CAE abra en esta visita a la pantalla) o hay búsqueda.</param>
/// <param name="ResumenCalendario">Texto del pliegue «N vencimientos y envíos en calendario»; null si no hay nada plegado.</param>
/// <param name="ResumenCabecera">Recuento que se enseña en la cabecera cuando el grupo está plegado.</param>
/// <param name="Peor">Severidad más alta del grupo (Bloqueo gana); la cabecera la enseña aunque esté plegado y el borde rojo marca los grupos con un Bloqueo.</param>
public sealed record GrupoMiTrabajo(
    string Clave,
    string Etiqueta,
    Guid? TenantId,
    int Total,
    bool Plegado,
    IReadOnlyList<FilaMiTrabajo> Filas,
    string? ResumenCalendario,
    string? ResumenCabecera,
    SeveridadMiTrabajo? Peor = null);

/// <summary>
/// Tramo de filas consecutivas de la misma gestión sobre el mismo trabajador
/// (D-03): <see cref="Colapsable"/> cuando son al menos
/// <see cref="MiTrabajoVista.MinimoParaAgrupar"/>. Solo cambia cómo se pinta; las
/// filas, sus acciones y los recuentos son los mismos.
/// </summary>
public sealed record LoteMiTrabajo(string Clave, IReadOnlyList<FilaMiTrabajo> Filas, bool Colapsable);

/// <param name="AlcanceCero">Quien mira no alcanza nada en este Tenant (<see cref="MiTrabajoTenantDto.AlcanceCero"/>).</param>
public sealed record FilaCarteraMiTrabajo(Guid TenantId, string Nombre, int Total, int Bloqueos, bool AlcanceCero);

/// <summary>
/// Lógica de presentación de Mi trabajo Gen2 (mockup «Cola operativa
/// multi-Tenant», <c>visible()</c>/<c>renderVals()</c>), sin Blazor, para
/// probarla directamente. Todo lo que filtra aquí ya llegó autorizado por
/// Tenant desde <see cref="ObtenerMiTrabajoAgregadoQuery"/>: este filtro es
/// de interfaz, nunca de seguridad.
/// </summary>
public sealed class MiTrabajoVista
{
    private readonly IReadOnlyList<FilaMiTrabajo> _cartera;

    // La página pregunta lo mismo muchas veces en cada pintado (grupos, filas visibles, un recuento por chip, titular…) y la
    // cartera de esta instancia no cambia: se guarda la última respuesta. La clave lleva una COPIA de lo desplegado, porque la
    // página reutiliza y modifica sus conjuntos, y la cultura, porque los rótulos y la búsqueda dependen de ella.
    private ClaveAmbito? _claveAmbito;
    private IReadOnlyList<FilaMiTrabajo> _ambito = [];
    private Dictionary<TipoTareaMiTrabajo, int>? _porChip;
    private ClaveFiltro? _claveFiltro;
    private IReadOnlyList<FilaMiTrabajo>? _alcance;
    private IReadOnlyList<FilaMiTrabajo>? _visibles;
    private IReadOnlyList<GrupoMiTrabajo>? _grupos;

    private sealed record ClaveAmbito(Guid? TenantId, string Busqueda, string Cultura);

    private sealed record ClaveFiltro(FiltroMiTrabajo Escalares, string Cultura, string[] Abiertos, Guid[] Tenants, SeveridadMiTrabajo[] Severidades)
    {
        public static ClaveFiltro De(FiltroMiTrabajo filtro) => new(
            filtro with { Abiertos = null, TenantsAbiertos = null, SeveridadesAbiertas = null }, CulturaActual,
            [.. filtro.Abiertos ?? new HashSet<string>()], [.. filtro.TenantsAbiertos ?? new HashSet<Guid>()],
            [.. filtro.SeveridadesAbiertas ?? new HashSet<SeveridadMiTrabajo>()]);

        public bool Vale(FiltroMiTrabajo filtro) =>
            Escalares == (filtro with { Abiertos = null, TenantsAbiertos = null, SeveridadesAbiertas = null }) && Cultura == CulturaActual
            && Iguales(Abiertos, filtro.Abiertos) && Iguales(Tenants, filtro.TenantsAbiertos) && Iguales(Severidades, filtro.SeveridadesAbiertas);

        private static bool Iguales<T>(T[] copia, IReadOnlySet<T>? actual) => actual is null ? copia.Length == 0 : actual.SetEquals(copia);
    }

    private static string CulturaActual => $"{CultureInfo.CurrentCulture.Name}|{CultureInfo.CurrentUICulture.Name}";

    /// <summary>Olvida lo guardado si el filtro ya no es el de la última pregunta.</summary>
    private void Situar(FiltroMiTrabajo filtro)
    {
        if (_claveFiltro?.Vale(filtro) == true) return;
        _claveFiltro = ClaveFiltro.De(filtro);
        _alcance = null;
        _visibles = null;
        _grupos = null;
    }

    public MiTrabajoVista(MiTrabajoAgregadoDto datos)
    {
        // Contrato § 10 (decisión del propietario): el Operador CAE no gestiona
        // su propio Tenant desde aquí. Que ObtenerClientesAutorizadosQuery lo
        // devuelva no basta para meterlo en la cartera.
        var gestionados = datos.Tenants.Where(t => !t.EsOrigen).ToList();
        Cartera = gestionados
            .Select(t => new FilaCarteraMiTrabajo(t.TenantId, t.TenantNombre, t.Resumen.TotalAcciones, t.Resumen.Bloqueos, t.AlcanceCero))
            .ToList();
        _cartera = gestionados.SelectMany((t, orden) => Aplanar(t, orden)).ToList();
        // Mismo criterio § 10: si el que falló es el Tenant de origen, a la
        // cartera no le falta nada.
        NoConsultados = datos.NoConsultados.Where(t => !t.EsOrigen).Select(t => t.TenantNombre).ToList();
    }

    public IReadOnlyList<FilaCarteraMiTrabajo> Cartera { get; }

    // La propagación usa las mismas filas autorizadas y los mismos estados de
    // acreditación de la cola. No crea tareas ni suma otra vez sus totales.
    public IReadOnlyList<FilaMiTrabajo> Propagaciones(FiltroMiTrabajo filtro) => Alcance(filtro)
        .Where(f => f.Item.EsPropagacionPendiente && f.Item.DocumentoId is not null)
        .OrderBy(f => f.Severidad)
        .ThenBy(f => f.Item.Fecha ?? DateOnly.MaxValue)
        .ThenBy(f => f.OrdenTenant)
        .ToList();

    /// <summary>El documento de la fila (el título de la propagación). Las propagaciones siempre lo traen; <c>null</c> si no.</summary>
    public static string? UrlDocumento(FilaMiTrabajo fila) =>
        fila.Item.DocumentoId is { } documentoId ? $"/documentos?documentoId={documentoId}" : null;

    public static string DestinoPropagacion(FilaMiTrabajo fila) => string.Join(" · ",
        new[] { fila.TenantNombre, fila.Item.ClienteNombre, fila.Item.CentroNombre }
            .Where(n => !string.IsNullOrWhiteSpace(n)));

    /// <summary>
    /// Empresas de la cartera cuya cola no se pudo consultar (FS-07). No están
    /// en <see cref="Cartera"/>: no se sabe si tienen trabajo pendiente, y
    /// pintarlas a cero las daría por al día.
    /// </summary>
    public IReadOnlyList<string> NoConsultados { get; }

    /// <summary>
    /// El ámbito elegido incluye alguna Empresa que no se pudo consultar: sin
    /// filtro de Empresa, «al día» o «ningún bloqueo» afirmarían algo sobre una
    /// cola que nadie ha visto. Con una Empresa filtrada, esa sí se consultó.
    /// </summary>
    public bool Incompleta(FiltroMiTrabajo filtro) => filtro.TenantId is null && NoConsultados.Count > 0;

    /// <summary>
    /// Nada que vigilar en el ámbito elegido (P2.3 de la demo a Dirección): la
    /// Empresa filtrada tiene alcance cero o, sin filtro, ninguna Empresa de la
    /// cartera tiene alcance —incluido no tener ninguna—. Es lo que separa una
    /// cola vacía «sin Asignación de Cartera» de una cartera al día, que exige
    /// al menos una Empresa con alcance y ningún pendiente. Una Empresa que no
    /// se pudo consultar tampoco es «nada que vigilar». Solo lee lo que la
    /// Query ya resolvió; no filtra nada.
    /// </summary>
    public bool SinAlcance(FiltroMiTrabajo filtro) => filtro.TenantId is { } id
        ? Cartera.FirstOrDefault(t => t.TenantId == id)?.AlcanceCero ?? true
        : NoConsultados.Count == 0 && Cartera.All(t => t.AlcanceCero);

    public int TotalCartera => _cartera.Count;

    private static IEnumerable<FilaMiTrabajo> Aplanar(MiTrabajoTenantDto tenant, int orden)
    {
        var bloqueoActuacion = tenant.BloqueoActuacion.Grupos.SelectMany(g => g.Items).Concat(tenant.BloqueoActuacion.SinGrupo);
        foreach (var item in bloqueoActuacion)
            yield return new(tenant.TenantId, tenant.TenantNombre, orden,
                ObtenerMiTrabajoAgregadoQueryHandler.EsBloqueo(item) ? SeveridadMiTrabajo.Bloqueo : SeveridadMiTrabajo.Actuacion, item);
        foreach (var item in tenant.Proximos)
            yield return new(tenant.TenantId, tenant.TenantNombre, orden, SeveridadMiTrabajo.Proximo, item);
        foreach (var item in tenant.Seguimiento)
            yield return new(tenant.TenantId, tenant.TenantNombre, orden, SeveridadMiTrabajo.Seguimiento, item);
    }

    /// <summary>Tenant elegido + búsqueda, nunca la severidad: base de los recuentos de los chips.</summary>
    public IReadOnlyList<FilaMiTrabajo> Ambito(FiltroMiTrabajo filtro)
    {
        var clave = new ClaveAmbito(filtro.TenantId, filtro.Busqueda, CulturaActual);
        if (clave != _claveAmbito)
        {
            _ambito = _cartera.Where(f => (filtro.TenantId is null || f.TenantId == filtro.TenantId) && CoincideBusqueda(f, filtro.Busqueda)).ToList();
            _porChip = null;
            _claveAmbito = clave;
        }
        return _ambito;
    }

    /// <summary>
    /// Chip de tipo propio de la fila, sale solo del Tipo del ítem y no mira la severidad: un Vencido que además bloquea un
    /// Centro sigue siendo «Vencidos». Null para lo que ningún chip de tipo nombra (por vencer, pendiente de envío, próximo,
    /// seguimiento, rechazada de plataforma, urgente): solo «Todos» —y «Bloquea centro», si bloquea— lo alcanza.
    /// </summary>
    public static TipoTareaMiTrabajo? TipoDeTarea(FilaMiTrabajo fila) =>
        fila.Item.Tipo switch
        {
            TipoItemBandeja.Vencido or TipoItemBandeja.PlataformaVencida => TipoTareaMiTrabajo.Vencidos,
            TipoItemBandeja.Faltante => TipoTareaMiTrabajo.Faltantes,
            TipoItemBandeja.SugerenciaVisitaUrgente or TipoItemBandeja.VisitaUrgente => TipoTareaMiTrabajo.Visitas,
            TipoItemBandeja.RevisionIa => TipoTareaMiTrabajo.RevisionIa,
            TipoItemBandeja.DeteccionPendiente => TipoTareaMiTrabajo.Detecciones,
            _ => null
        };

    /// <summary>
    /// El único chip de tipo en el que cae la fila: los chips son una partición de «Todos» (decisión de Chris, 2026-11-06,
    /// «su tipo»), así que ninguna fila está en dos y la suma de los chips no pasa de «Todos». Manda el tipo propio del ítem
    /// (<see cref="TipoDeTarea"/>): un Vencido, una PlataformaVencida, un Faltante o una SugerenciaVisitaUrgente que además
    /// bloquea un Centro va a «Vencidos», «Faltantes» o «Visitas», no a «Bloquea centro». «Bloquea centro» recoge solo la
    /// severidad Bloqueo de lo que no tiene chip de tipo propio (RequisitoPendiente, PlataformaRechazada que bloquea). Null
    /// para lo que no tiene ningún chip (solo «Todos»); «Gestiones» no tiene fuente y no recibe ninguna fila.
    /// </summary>
    public static TipoTareaMiTrabajo? ChipDeTarea(FilaMiTrabajo fila) =>
        TipoDeTarea(fila) ?? (fila.Severidad == SeveridadMiTrabajo.Bloqueo ? TipoTareaMiTrabajo.BloqueaCentro : null);

    /// <summary>
    /// Si la fila cae en el chip de tipo: pertenencia única (<see cref="ChipDeTarea"/>). El filtrado (<see cref="Alcance"/>) y
    /// los recuentos (<see cref="ContarTipo"/>) usan esta misma función, así que lo que el chip cuenta es lo que enseña.
    /// </summary>
    public static bool EnChip(FilaMiTrabajo fila, TipoTareaMiTrabajo tipo) => ChipDeTarea(fila) == tipo;

    /// <summary>Recuento de un chip de tipo sobre el ámbito (Empresa elegida y búsqueda), nunca sobre el propio chip.</summary>
    public int ContarTipo(FiltroMiTrabajo filtro, TipoTareaMiTrabajo? tipo)
    {
        var ambito = Ambito(filtro);
        if (tipo is not { } t) return ambito.Count;
        _porChip ??= ambito.Select(ChipDeTarea).OfType<TipoTareaMiTrabajo>().GroupBy(chip => chip).ToDictionary(g => g.Key, g => g.Count());
        return _porChip.GetValueOrDefault(t);
    }

    public int Contar(FiltroMiTrabajo filtro, SeveridadMiTrabajo? severidad)
    {
        var ambito = Ambito(filtro);
        return severidad is null ? ambito.Count : ambito.Count(f => f.Severidad == severidad);
    }

    /// <summary>Filas que casan con todos los filtros, antes de aplicar ningún pliegue.</summary>
    public IReadOnlyList<FilaMiTrabajo> Alcance(FiltroMiTrabajo filtro)
    {
        Situar(filtro);
        return _alcance ??= Ambito(filtro)
            .Where(f => (filtro.Severidad is null || f.Severidad == filtro.Severidad) && (filtro.Tipo is not { } tipo || EnChip(f, tipo))).ToList();
    }

    /// <summary>
    /// Filas que se pintan, en orden de pantalla — la misma secuencia que
    /// recorren j/k. Con «Todas», Próximo y Seguimiento quedan plegados tras el
    /// resumen de calendario hasta que el Gestor CAE lo abre (mockup:
    /// <c>abiertos</c>). En modo Tenant, además, solo se enseñan las filas de los Tenants
    /// que están desplegados (<see cref="FiltroMiTrabajo.TenantsAbiertos"/>: el primer grupo
    /// al terminar la carga y los que el Gestor CAE abre). Una búsqueda activa anula todo pliegue: el buscador
    /// tiene que alcanzar cada gestión de la cartera (contrato § 5, que corrige
    /// en esto al mockup, donde el pliegue se aplicaba después del filtro).
    /// </summary>
    public IReadOnlyList<FilaMiTrabajo> Visibles(FiltroMiTrabajo filtro)
    {
        Situar(filtro);
        return _visibles ??= CalcularVisibles(filtro);
    }

    private IReadOnlyList<FilaMiTrabajo> CalcularVisibles(FiltroMiTrabajo filtro)
    {
        var abiertos = filtro.Abiertos ?? new HashSet<string>();
        var tenantsAbiertos = filtro.TenantsAbiertos ?? new HashSet<Guid>();
        var severidadesAbiertas = filtro.SeveridadesAbiertas ?? new HashSet<SeveridadMiTrabajo>();
        var pliega = PliegaCalendario(filtro);
        var buscando = BusquedaActiva(filtro);

        var lista = Alcance(filtro).AsEnumerable();
        lista = filtro.Agrupar == AgruparMiTrabajo.Tenant
            ? lista.Where(f => (buscando || tenantsAbiertos.Contains(f.TenantId)) && (!pliega || EsUrgente(f) || abiertos.Contains(f.TenantId.ToString())))
            : lista.Where(f => (buscando || severidadesAbiertas.Contains(f.Severidad)) && (!pliega || EsUrgente(f) || abiertos.Contains(f.Severidad.ToString())));

        var porCliente = filtro.Orden == OrdenMiTrabajo.Cliente;
        return (filtro.Agrupar == AgruparMiTrabajo.Tenant
                ? (porCliente
                    ? lista.OrderBy(f => f.OrdenTenant).ThenBy(ClaveCliente).ThenBy(ClaveCentro).ThenBy(f => f.Severidad)
                    : lista.OrderBy(f => f.OrdenTenant).ThenBy(f => f.Severidad).ThenBy(ClaveCliente).ThenBy(ClaveCentro))
                : (porCliente
                    ? lista.OrderBy(f => f.Severidad).ThenBy(ClaveCliente).ThenBy(ClaveCentro).ThenBy(f => f.OrdenTenant)
                    : lista.OrderBy(f => f.Severidad).ThenBy(f => f.OrdenTenant).ThenBy(ClaveCliente).ThenBy(ClaveCentro)))
            .ToList();
    }

    public IReadOnlyList<GrupoMiTrabajo> Grupos(FiltroMiTrabajo filtro)
    {
        Situar(filtro);
        return _grupos ??= CalcularGrupos(filtro);
    }

    private IReadOnlyList<GrupoMiTrabajo> CalcularGrupos(FiltroMiTrabajo filtro)
    {
        var abiertos = filtro.Abiertos ?? new HashSet<string>();
        var tenantsAbiertos = filtro.TenantsAbiertos ?? new HashSet<Guid>();
        var severidadesAbiertas = filtro.SeveridadesAbiertas ?? new HashSet<SeveridadMiTrabajo>();
        var alcance = Alcance(filtro);
        var visibles = Visibles(filtro);
        var grupos = new List<GrupoMiTrabajo>();

        if (filtro.Agrupar == AgruparMiTrabajo.Tenant)
        {
            foreach (var tenant in Cartera)
            {
                var delTenant = alcance.Where(f => f.TenantId == tenant.TenantId).ToList();
                if (delTenant.Count == 0) continue;

                var plegado = !BusquedaActiva(filtro) && !tenantsAbiertos.Contains(tenant.TenantId);
                var bloqueos = delTenant.Count(f => f.Severidad == SeveridadMiTrabajo.Bloqueo);
                var actuaciones = delTenant.Count(f => f.Severidad == SeveridadMiTrabajo.Actuacion);
                var resto = delTenant.Count - bloqueos - actuaciones;
                var calendarioPlegado = !plegado && PliegaCalendario(filtro) && resto > 0 && !abiertos.Contains(tenant.TenantId.ToString());

                grupos.Add(new GrupoMiTrabajo(
                    tenant.TenantId.ToString(), tenant.Nombre, tenant.TenantId, delTenant.Count, plegado,
                    plegado ? [] : visibles.Where(f => f.TenantId == tenant.TenantId).ToList(),
                    calendarioPlegado ? Plural(resto, "CalendarioPlegadoUno", "CalendarioPlegadoVarios") : null,
                    plegado ? ResumenPlegado(bloqueos, actuaciones, resto) : null,
                    delTenant.Min(f => f.Severidad)));
            }
        }
        else
        {
            foreach (var severidad in Enum.GetValues<SeveridadMiTrabajo>())
            {
                var filas = visibles.Where(f => f.Severidad == severidad).ToList();
                var total = alcance.Count(f => f.Severidad == severidad);
                if (total == 0) continue;

                if (!BusquedaActiva(filtro) && !severidadesAbiertas.Contains(severidad))
                {
                    grupos.Add(new GrupoMiTrabajo(severidad.ToString(), Etiqueta(severidad), null, total, true, [], null, null, severidad));
                    continue;
                }

                var plegado = PliegaCalendario(filtro) && !EsUrgente(severidad) && !abiertos.Contains(severidad.ToString());
                if (plegado)
                {
                    if (total > 0)
                        grupos.Add(new GrupoMiTrabajo(severidad.ToString(), Etiqueta(severidad), null, total, false, [],
                            ResumenSeveridadPlegada(severidad, total), null, severidad));
                }
                else if (filas.Count > 0)
                {
                    grupos.Add(new GrupoMiTrabajo(severidad.ToString(), Etiqueta(severidad), null, total, false, filas, null, null, severidad));
                }
            }
        }

        return grupos;
    }

    /// <summary>Tramos de la misma gestión sobre el mismo trabajador a partir de los que se pliegan en una sola fila.</summary>
    public const int MinimoParaAgrupar = 3;

    /// <summary>
    /// Agrupa filas consecutivas del mismo Tipo, trabajador, severidad, Cliente
    /// empresarial, plataforma y Centro (D-03: 10
    /// «Pendiente de envío» por trabajador). Nunca pliega un Bloqueo —lo que
    /// bloquea se ve entero— ni filas sin trabajador. Conserva el orden de pantalla.
    /// </summary>
    public static IReadOnlyList<LoteMiTrabajo> AgruparPorTrabajador(IReadOnlyList<FilaMiTrabajo> filas)
    {
        var lotes = new List<LoteMiTrabajo>();
        var repeticiones = new Dictionary<string, int>();
        var i = 0;
        while (i < filas.Count)
        {
            var clave = ClaveLote(filas[i]);
            var j = i + 1;
            while (clave is not null && j < filas.Count && ClaveLote(filas[j]) == clave) j++;
            var tramo = filas.Skip(i).Take(j - i).ToList();
            // Dos tramos con la misma clave base (otras filas de por medio) no pueden compartir
            // @key ni estado de apertura: se numera cada repetición.
            var unica = clave is null ? filas[i].Item.Id : $"{clave}#{repeticiones.GetValueOrDefault(clave)}";
            if (clave is not null) repeticiones[clave] = repeticiones.GetValueOrDefault(clave) + 1;
            lotes.Add(new LoteMiTrabajo(unica, tramo, clave is not null && tramo.Count >= MinimoParaAgrupar));
            i = j;
        }
        return lotes;
    }

    /// <summary>Identifica el tramo de la fila; null si la fila no se agrupa nunca.</summary>
    public static string? ClaveLote(FilaMiTrabajo fila) =>
        fila.Severidad == SeveridadMiTrabajo.Bloqueo || fila.Item.TrabajadorId is not { } trabajador
            ? null
            : $"{fila.TenantId}|{fila.Item.Tipo}|{trabajador}|{fila.Severidad}|{fila.Item.ClienteNombre}|{fila.Item.ProveedorNombre}|{fila.Item.Subtitulo}";

    public string Titular(FiltroMiTrabajo filtro)
    {
        var bloqueos = Contar(filtro, SeveridadMiTrabajo.Bloqueo);
        // «Ningún bloqueo hoy» afirmaría algo sobre una cartera que no hay.
        if (bloqueos == 0 && SinAlcance(filtro) && Ambito(filtro with { Busqueda = string.Empty }).Count == 0)
            return TextosMiTrabajo.Texto("TitularSinCartera");
        return bloqueos == 0
            ? TextosMiTrabajo.Texto(Incompleta(filtro) ? "TitularSinBloqueosIncompleta" : "TitularSinBloqueos")
            : Plural(bloqueos, "TitularBloqueosUno", "TitularBloqueosVarios");
    }

    public string Subtitular(FiltroMiTrabajo filtro)
    {
        var actuaciones = Contar(filtro, SeveridadMiTrabajo.Actuacion);
        var calendario = Contar(filtro, SeveridadMiTrabajo.Proximo) + Contar(filtro, SeveridadMiTrabajo.Seguimiento);
        var todaLaCartera = TextosMiTrabajo.Texto("AmbitoTodaLaCartera");
        var ambito = filtro.TenantId is { } id ? Cartera.FirstOrDefault(t => t.TenantId == id)?.Nombre ?? todaLaCartera : todaLaCartera;
        if (filtro.Severidad is { } severidad)
            ambito += " · " + Etiqueta(severidad).ToLowerInvariant();
        return TextosMiTrabajo.Formato("Subtitular", Plural(actuaciones, "AccionesUna", "AccionesVarias"), calendario, ambito);
    }

    public static bool EsUrgente(FilaMiTrabajo fila) => EsUrgente(fila.Severidad);

    private static bool EsUrgente(SeveridadMiTrabajo severidad) =>
        severidad is SeveridadMiTrabajo.Bloqueo or SeveridadMiTrabajo.Actuacion;

    public static string Etiqueta(SeveridadMiTrabajo severidad) => severidad switch
    {
        SeveridadMiTrabajo.Bloqueo => TextosMiTrabajo.Texto("SeveridadBloqueo"),
        SeveridadMiTrabajo.Actuacion => TextosMiTrabajo.Texto("SeveridadActuacion"),
        SeveridadMiTrabajo.Proximo => TextosMiTrabajo.Texto("SeveridadProximo"),
        _ => TextosMiTrabajo.Texto("SeveridadSeguimiento")
    };

    private static string ResumenSeveridadPlegada(SeveridadMiTrabajo severidad, int total) => severidad == SeveridadMiTrabajo.Proximo
        ? Plural(total, "ProximosPlegadosUno", "ProximosPlegadosVarios")
        : Plural(total, "SeguimientoPlegadoUno", "SeguimientoPlegadoVarios");

    private static string ResumenPlegado(int bloqueos, int actuaciones, int resto) => string.Join(" · ", new[]
    {
        bloqueos == 0 ? null : Plural(bloqueos, "BloqueosUno", "BloqueosVarios"),
        actuaciones == 0 ? null : TextosMiTrabajo.Formato("PorActuar", actuaciones),
        resto == 0 ? null : TextosMiTrabajo.Formato("EnCalendario", resto)
    }.Where(p => p is not null));

    /// <summary>
    /// Línea de sujeto de la fila y del detalle (contrato § 14). Si el sujeto es
    /// la Empresa propia del Tenant, «Documentación de empresa»: repetir su
    /// nombre dentro del grupo de esa misma Empresa no dice nada. Si es una
    /// Subcontrata, «Subcontrata · nombre», para no confundirla con el Tenant.
    /// Solo sustituye el nombre del principio: lo que va detrás (el motivo de
    /// un rechazo o de una revisión IA) se conserva. Sin
    /// <see cref="ItemBandejaDto.EmpresaEsPropia"/>, o si el subtítulo no empieza
    /// por el nombre de la Empresa, se pinta el subtítulo tal cual.
    /// </summary>
    public static string Sujeto(ItemBandejaDto item)
    {
        if (item.EmpresaEsPropia is not { } esPropia
            || item.EmpresaNombre is not { Length: > 0 } nombre
            || !item.Subtitulo.StartsWith(nombre, StringComparison.Ordinal))
            return item.Subtitulo;

        var rotulo = esPropia
            ? TextosMiTrabajo.Texto("SujetoEmpresaPropia")
            : TextosMiTrabajo.Formato("SujetoSubcontrata", nombre);
        return rotulo + item.Subtitulo[nombre.Length..];
    }

    /// <summary>Singular con su clave propia («1 bloqueo»), plural con el número como {0}.</summary>
    internal static string Plural(int n, string claveUno, string claveVarios) =>
        n == 1 ? TextosMiTrabajo.Texto(claveUno) : TextosMiTrabajo.Formato(claveVarios, n);

    private static bool BusquedaActiva(FiltroMiTrabajo filtro) => !string.IsNullOrWhiteSpace(filtro.Busqueda);

    private static bool PliegaCalendario(FiltroMiTrabajo filtro) => filtro.Severidad is null && filtro.Tipo is null && !BusquedaActiva(filtro);

    private static bool CoincideBusqueda(FilaMiTrabajo fila, string busqueda)
    {
        if (string.IsNullOrWhiteSpace(busqueda)) return true;
        var item = fila.Item;
        var texto = string.Join(' ', item.Titulo, item.Subtitulo, Sujeto(item), item.ClienteNombre, item.EmpresaNombre, item.TrabajadorNombre, item.ProveedorNombre, fila.TenantNombre, item.CentroNombre);
        return texto.Contains(busqueda.Trim(), StringComparison.CurrentCultureIgnoreCase);
    }

    // «zzz» del mockup: el trabajo sin Cliente empresarial resuelto va al final.
    private static string ClaveCliente(FilaMiTrabajo fila) => fila.Item.ClienteNombre ?? "￿";

    private static string ClaveCentro(FilaMiTrabajo fila) => fila.Item.Subtitulo ?? string.Empty;
}

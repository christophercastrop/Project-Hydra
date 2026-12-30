using System.Text.Json;
using CaeManager.Application.Centros;

namespace CaeManager.Application.Dashboard;

internal sealed record ActoAuditado(string Tipo, Guid Id, DateTime FechaUtc, bool Alta, string? Datos);
internal sealed record ActoCentro(string Tipo, Guid Id, DateTime FechaUtc, Guid? Referencia = null, DateTime? Baja = null);

/// <summary>
/// Usa las altas del interceptor de auditoría, incluso las de filas después anuladas o borradas.
/// Solo conserva identificadores e instantes. No importa la fecha prevista de la Visita o del trabajo.
/// </summary>
internal sealed class ActividadDeCentros
{
    private static readonly string[] Directos =
    [
        "Asignacion", "Visita", "Gestion", "Incidencia", "VerificacionExternaSubcontrata",
        "DocumentoGenerado", "SolicitudPrioridadDocumento", "RegistroAcceso", "SolicitudPermisoTrabajoCentro",
        "TrabajoProgramadoCentro", "SucesoPreventivoCentro", "DocumentoInformacionCentro",
    ];

    internal static readonly string[] Tipos =
    [
        .. Directos, "Centro", "Proyecto", "ProyectoTecnico", "Documento", "CanalGestionDocumental",
        "AcreditacionDocumentoPlataforma", "ReclamacionDocumental", "EnvioReclamacion", "Mensaje",
    ];

    private readonly ILookup<Guid, ActoCentro> historial;
    private readonly ILookup<Guid, DateTime> actividad;
    private readonly ILookup<Guid, DateTime> dudasPorCentro;
    private readonly ILookup<Guid, DateTime> dudas;
    private readonly CierresDeAltas cierres;

    internal ActividadDeCentros(IEnumerable<ActoCentro> actos, CierresDeAltas? cierres = null)
    {
        this.cierres = cierres ?? new CierresDeAltas();
        var filas = actos.ToLookup(a => a.Tipo);
        historial = filas["Alta"].Concat(filas["Baja"]).Concat(filas["Restauracion"])
            .Concat(filas["RestauracionEnFoto"]).ToLookup(a => a.Id);
        var proyectos = Indice(filas["Proyecto"]);
        var canales = Indice(filas["CanalGestionDocumental"]);
        var acreditaciones = Indice(filas["CanalDeAcreditacion"].Concat(filas["GestionDeCanal"].Where(a => a.Referencia.HasValue)));
        var confirmados = new List<(Guid Centro, DateTime Fecha)>();
        var inciertos = new List<(Guid ClienteEmpresarialId, DateTime Fecha)>();

        void Anotar(Guid? centro, ActoCentro acto)
        {
            if (centro is { } id && id != Guid.Empty)
                confirmados.Add((id, acto.FechaUtc));
            else
                inciertos.Add((Guid.Empty, acto.FechaUtc));
        }

        foreach (var acto in filas["Directo"].Concat(filas["ReclamacionEnCentro"]))
            Anotar(acto.Referencia, acto);
        foreach (var acto in filas["EnProyecto"])
            Anotar(proyectos.GetValueOrDefault(acto.Referencia ?? Guid.Empty), acto);
        foreach (var acto in filas["GestionDeCanal"])
        {
            var canal = acto.Referencia ?? acreditaciones.GetValueOrDefault(acto.Id);
            Anotar(canales.GetValueOrDefault(canal), acto);
        }
        foreach (var acto in filas["Reclamacion"].Concat(filas["Incompleto"]))
            inciertos.Add((acto.Referencia ?? Guid.Empty, acto.FechaUtc));

        // El enlace solo identifica el destino. Cada salida conserva su propio instante,
        // también si hay varias entregas por SMTP o si la cabecera se guarda en otro mes.
        var porCentro = filas["SalidaPrioridad"].Select(a => (Centro: a.Id, Fecha: a.FechaUtc)).ToList();
        var enlaces = Indice(filas["EnvioEnlazado"]);
        var porReclamacion = Indice(filas["Reclamacion"]);
        var enCentro = Indice(filas["ReclamacionEnCentro"]);
        // La creación previa solo es indicio si se acredita una entrega SMTP.
        // Las salidas sin confirmar llevan su propio instante, también en los reintentos.
        var entregados = filas["EntregaSmtp"].Concat(filas["EntregaPosterior"]).Select(a => a.Id).ToHashSet();
        var inicios = filas["EnvioCreado"].Where(a => entregados.Contains(a.Id));
        foreach (var salida in inicios.Concat(filas["EntregaSmtp"]).Concat(filas["SalidaBuzon"]))
        {
            var id = enlaces.GetValueOrDefault(salida.Id);
            if (id != Guid.Empty && enCentro.TryGetValue(id, out var centro) && centro != Guid.Empty)
                porCentro.Add((centro, salida.FechaUtc));
            else
                inciertos.Add((id == Guid.Empty ? Guid.Empty : porReclamacion.GetValueOrDefault(id), salida.FechaUtc));
        }

        dudasPorCentro = porCentro.ToLookup(p => p.Centro, p => p.Fecha);
        actividad = confirmados.ToLookup(p => p.Centro, p => p.Fecha);
        dudas = inciertos.ToLookup(p => p.ClienteEmpresarialId, p => p.Fecha);
    }

    private static Dictionary<Guid, Guid> Indice(IEnumerable<ActoCentro> filas) =>
        filas.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First().Referencia ?? Guid.Empty);

    internal DateTime? AltaDelMes(CentroMedido centro, DateTime inicio, DateTime fin, DateTime corte)
    {
        var creacion = centro.Vida.CreadoEnUtc;
        if (creacion < CorteDeMesDeNegocio.InicioAltasConActividadUtc || creacion >= fin || creacion > corte)
            return null;
        if (cierres.PrimerCobro(centro.Id) < inicio)
            return null;
        if (creacion >= inicio)
            return creacion;
        if (!historial.Contains(centro.Id))
            return null;

        // La primera restauración del mes fija el tramo de cobro. Para decidir la exención
        // solo cuenta la actividad en los intervalos en que el Centro de Trabajo estuvo de alta.
        var restauraciones = historial[centro.Id].Where(a => (a.Tipo is "Restauracion" or "RestauracionEnFoto")
            && a.FechaUtc > creacion && a.FechaUtc <= corte && a.FechaUtc < fin).Select(a => a.FechaUtc);
        var delMes = restauraciones.Where(f => f >= inicio).Min(f => (DateTime?)f);
        if (delMes is null)
            return null;

        foreach (var grupo in restauraciones.Where(f => f < inicio).Prepend(creacion).GroupBy(CorteDeMesDeNegocio.MesDe))
        {
            var (anyo, mes) = grupo.Key;
            var alta = grupo.Min();
            var finAnterior = CorteDeMesDeNegocio.FinEnUtc(anyo, mes);
            var exenta = cierres.Cerrado(anyo, mes)
                ? cierres.Exenta(centro, alta)
                : Motivo(centro, finAnterior, finAnterior, alta) == MotivoAltaCentro.SinActividad;
            if (!exenta)
                return null;
        }
        return delMes;
    }

    internal MotivoAltaCentro Motivo(CentroMedido centro, DateTime corte, DateTime fin, DateTime? inicioAlta = null)
    {
        // El cobro de una restauración posterior acredita la exención de las altas previas.
        // Conservarla incluso si llega actividad tardía. Al recerrar el mes del cobro se
        // necesitará esa línea para distinguir una exención de una foto sin desglose.
        if (cierres.PrimerCobro(centro.Id) >= fin)
            return MotivoAltaCentro.SinActividad;

        var alta = inicioAlta ?? centro.Vida.CreadoEnUtc;
        if (historial[centro.Id].Any(a => a.Tipo == "RestauracionEnFoto" && a.FechaUtc == alta))
            return MotivoAltaCentro.ActividadDesconocida;
        // La baja rige al marcar la ficha, aunque el lote termine de guardarse después del corte.
        // El orden del historial sigue siendo el de los guardados, incluidas las restauraciones.
        var cambios = historial[centro.Id].Where(a => a.FechaUtc >= alta
            && (a.Baja ?? a.FechaUtc) <= corte && (a.Baja ?? a.FechaUtc) < fin)
            .OrderBy(a => a.FechaUtc).ToArray();
        var ultimo = cambios.LastOrDefault();
        // Restaurar borra la baja en la ficha. Para un corte anterior a la restauración manda el historial.
        var bajaActual = centro.Vida.EliminadoEnUtc;
        var baja = bajaActual <= corte && bajaActual < fin ? bajaActual : ultimo?.Baja ?? bajaActual;
        if (baja is null)
            return centro.Vida.EstaEliminado ? MotivoAltaCentro.ActividadDesconocida : MotivoAltaCentro.Ordinaria;
        if (baja >= fin || baja > corte)
            return MotivoAltaCentro.Ordinaria;

        // Para eximir hay que poder emparejar cada alta o restauración con su baja.
        // PostgreSQL conserva microsegundos. El JSON de auditoría también puede tener la séptima cifra.
        if (ultimo?.Baja is not { } registrada || registrada.Ticks / 10 != baja.Value.Ticks / 10
            || cambios.Length % 2 != 0 || (alta != centro.Vida.CreadoEnUtc && cambios[0].FechaUtc != alta))
            return MotivoAltaCentro.ActividadDesconocida;

        var intervalos = new List<(DateTime Desde, DateTime Hasta)>(cambios.Length / 2);
        for (var i = 0; i < cambios.Length; i += 2)
        {
            var inicio = cambios[i];
            var creacion = i == 0 && alta == centro.Vida.CreadoEnUtc;
            var desde = i == 0 ? alta : inicio.FechaUtc;
            var finIntervalo = i + 1 == cambios.Length - 1 ? baja : cambios[i + 1].Baja;
            if (inicio.Tipo != (creacion ? "Alta" : "Restauracion") || finIntervalo is not { } hasta
                || hasta < desde || (i > 0 && desde < intervalos[^1].Hasta))
                return MotivoAltaCentro.ActividadDesconocida;
            intervalos.Add((desde, hasta));
        }

        bool EnVida(DateTime fecha) => intervalos.Any(t => fecha >= t.Desde && fecha <= t.Hasta);
        if (actividad[centro.Id].Any(EnVida))
            return MotivoAltaCentro.ConActividad;
        if (dudasPorCentro[centro.Id].Any(EnVida))
            return MotivoAltaCentro.ActividadDesconocida;
        return dudas[Guid.Empty].Any(EnVida) || dudas[centro.ClienteEmpresarialId].Any(EnVida)
            ? MotivoAltaCentro.ActividadDesconocida : MotivoAltaCentro.SinActividad;
    }

    internal static ActoCentro Extraer(ActoAuditado fila)
    {
        ActoCentro Acto(string tipo, Guid? referencia = null, DateTime? baja = null, Guid? id = null) =>
            new(tipo, id ?? fila.Id, fila.FechaUtc, referencia, baja);

        if (fila.Datos is null)
            return Acto("Incompleto");

        try
        {
            using var json = JsonDocument.Parse(fila.Datos);
            var datos = json.RootElement;
            if (datos.ValueKind != JsonValueKind.Object)
                return Acto("Incompleto");

            Guid? Id(string campo) => datos.TryGetProperty(campo, out var valor)
                && valor.ValueKind == JsonValueKind.String && valor.TryGetGuid(out var id) ? id : null;

            bool NoEsInicial(string campo) => datos.TryGetProperty(campo, out var valor)
                && valor.ValueKind == JsonValueKind.Number && valor.TryGetInt32(out var numero) && numero != 0;

            if (Directos.Contains(fila.Tipo))
            {
                if (fila.Tipo == "DocumentoGenerado" && datos.TryGetProperty("CentroId", out var centro)
                    && centro.ValueKind == JsonValueKind.Null)
                    return Acto("Ignorar");
                return Acto("Directo", Id("CentroId"));
            }

            switch (fila.Tipo)
            {
                case "Centro":
                    if (datos.TryGetProperty("EliminadoEnUtc", out var fecha) && fecha.ValueKind == JsonValueKind.String)
                        return fecha.TryGetDateTime(out var baja) ? Acto("Baja", baja: baja) : Acto("Incompleto");
                    if (fila.Alta)
                        return Acto("Alta");
                    if (datos.TryGetProperty("EstaEliminado", out var eliminado) && eliminado.ValueKind == JsonValueKind.False)
                        return Acto("Restauracion");
                    break;
                case "Proyecto":
                case "CanalGestionDocumental":
                    return Acto(fila.Tipo, Id("CentroId"));
                case "ProyectoTecnico":
                    return Acto("EnProyecto", Id("ProyectoId"));
                case "Documento":
                    if (Id("ProyectoId") is { } proyecto)
                        return Acto("EnProyecto", proyecto);
                    if (fila.Alta && (!datos.TryGetProperty("ProyectoId", out var destino) || destino.ValueKind != JsonValueKind.Null))
                        return Acto("Incompleto");
                    break;
                case "AcreditacionDocumentoPlataforma":
                    var canal = Id("CanalGestionDocumentalId");
                    // La fila automática nace pendiente y sin vigencia confirmada. Una confirmación manual
                    // de vigencia también es gestión aunque no haya cambiado el estado de subida.
                    if (NoEsInicial("Estado") || NoEsInicial("EstadoVigencia") || Id("UltimoCambioEstadoAManoId") is not null)
                        return Acto("GestionDeCanal", canal);
                    if (fila.Alta && !datos.TryGetProperty("Estado", out _))
                        return Acto("Incompleto");
                    if (fila.Alta)
                        return Acto("CanalDeAcreditacion", canal);
                    break;
                case "EnvioReclamacion":
                    if (Id("ReclamacionDocumentalId") is { } reclamacion)
                        return Acto("EnvioEnlazado", reclamacion);
                    // El interceptor usa los nombres de los campos mapeados por EF.
                    bool HayEntregas(string campo) => datos.TryGetProperty(campo, out var lista)
                        && lista.ValueKind == JsonValueKind.Array && lista.GetArrayLength() > 0;
                    if (HayEntregas("_entregados") || HayEntregas("_entregadosEnCopia"))
                        return Acto("EntregaSmtp");
                    return Acto(fila.Alta ? "EnvioCreado" : "Ignorar");
                case "ReclamacionDocumental":
                    if (Id("CentroId") is { } acreditado)
                        return Acto("ReclamacionEnCentro", acreditado);
                    if (Id("ClienteId") is { } cliente)
                        return Acto("Reclamacion", cliente);
                    return Acto("Reclamacion");
                case "Mensaje":
                    if (!datos.TryGetProperty("criterios", out var criterios) || criterios.ValueKind != JsonValueKind.Object
                        || !criterios.TryGetProperty("origen", out var origen) || origen.ValueKind != JsonValueKind.String)
                        return Acto("Incompleto");
                    // La autorización previa a Graph también se conserva si el envío falla.
                    if (criterios.TryGetProperty("intento", out var intento)
                        && intento.ValueKind == JsonValueKind.String && intento.ValueEquals("true"))
                        return Acto("Ignorar");

                    ActoCentro Salida(string campo, string tipo) =>
                        criterios.TryGetProperty(campo, out var valor) && valor.ValueKind == JsonValueKind.String
                            && valor.TryGetGuid(out var id) && id != Guid.Empty
                            ? Acto(tipo, id: id) : Acto("Incompleto");

                    return origen.GetString() switch
                    {
                        "PrioridadValidacion" => Salida("centroId", "SalidaPrioridad"),
                        "Reclamacion" => Salida("envioReclamacionId", "SalidaBuzon"),
                        _ => Acto("Ignorar"),
                    };
            }

            return Acto("Ignorar");
        }
        catch (JsonException)
        {
            return Acto("Incompleto");
        }
    }
}

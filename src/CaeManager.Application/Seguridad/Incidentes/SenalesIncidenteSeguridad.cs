using CaeManager.Application.Common;
using CaeManager.Domain.Plataforma;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Seguridad.Incidentes;

/// <inheritdoc cref="ISenalesIncidenteSeguridad"/>
/// <remarks>
/// Singleton: los contadores de ventana viven aquí. Registrar el incidente va por
/// <see cref="IRegistroIncidentesSeguridad"/>. Cada incidente alerta como mucho una vez:
/// una repetición dentro de la ventana de deduplicación no vuelve a avisar.
///
/// <para>
/// <b>Cuándo se registra una señal con umbral.</b> Al alcanzarlo, una vez por episodio de
/// <see cref="VentanaDeslizantePorSujeto"/>. La extracción masiva se amplía además dentro del
/// episodio: de los Tenants afectados del incidente salen los destinatarios de sus avisos, así que
/// vuelve a registrarse cuando alcanza un Tenant que aún no consta, con
/// <see cref="VentanaDeslizantePorSujeto.MaximoEtiquetas"/> como tope de Tenants por episodio. El
/// acceso repetido a otro Tenant no se amplía. Un registro fallido se reintenta.
/// </para>
///
/// <para>
/// <b>Qué hace la base con una ampliación.</b> La une al incidente abierto y responde que no es
/// nuevo, sin otra alerta. Si no puede agrupar (sin usuario en el contexto, con otro usuario del
/// contexto, con el incidente ya descartado o pasada la ventana de deduplicación) abre otro, que
/// cita en su evidencia el primero y lleva todos los Tenants del episodio (solo los que faltaban, si
/// es el reintento de un episodio terminado). Cuándo alerta ese incidente aparte lo decide
/// <see cref="LimiteAlertasPorSujeto"/>.
/// </para>
/// </remarks>
public sealed class SenalesIncidenteSeguridad(
    IRegistroIncidentesSeguridad registro,
    IAlertaIncidenteSeguridad alerta,
    IOptions<OpcionesIncidentesSeguridad> opciones,
    TimeProvider reloj,
    ILogger<SenalesIncidenteSeguridad> logger) : ISenalesIncidenteSeguridad, IAlertasAplazadasIncidenteSeguridad
{
    private readonly VentanaDeslizantePorSujeto _filasExportadas = new(registraEtiquetasNuevas: true);
    private readonly VentanaDeslizantePorSujeto _documentosSensibles = new(registraEtiquetasNuevas: true);

    // Una sola para las dos ventanas: registran la misma señal.
    private readonly LimiteAlertasPorSujeto _alertasExtraccion = new();

    // Sus etiquetas son los Tenants pedidos, que elige quien envía la petición: solo evidencia.
    private readonly VentanaDeslizantePorSujeto _rechazosOtroTenant = new(registraEtiquetasNuevas: false);

    public static string SujetoUsuario(Guid usuarioId) => $"usuario:{usuarioId:D}";

    public Task InicioSesionNoReconocidoAsync(Guid usuarioId, Guid tenantPropietarioId, bool teniaContrasena, CancellationToken ct = default)
        => RegistrarAsync(
            SenalIncidenteSeguridad.InicioSesionNoReconocido, SujetoUsuario(usuarioId),
            () => ([tenantPropietarioId], new EvidenciaIncidenteSeguridad()
                .Con("usuario_id", usuarioId)
                .Con("tenant_propietario_cuenta_id", tenantPropietarioId)
                .Con("cuenta_con_contrasena_local", teniaContrasena)
                .Con("confirmado_en_utc", reloj.GetUtcNow().UtcDateTime)),
            alFallar: null);

    public Task ExportacionAsync(Guid actorRealUsuarioId, Guid? tenantId, int filas, CancellationToken ct = default)
        => ExtraccionAsync(_filasExportadas, "filas_exportadas_en_ventana", opciones.Value.UmbralFilasExportadas,
            actorRealUsuarioId, tenantId, filas);

    public Task DocumentoSensibleAbiertoAsync(Guid actorRealUsuarioId, Guid? tenantId, CancellationToken ct = default)
        => ExtraccionAsync(_documentosSensibles, "documentos_sensibles_en_ventana", opciones.Value.UmbralDocumentosSensibles,
            actorRealUsuarioId, tenantId, 1);

    /// <remarks>
    /// El Tenant afectado es el <b>de origen</b> del usuario, el único que se sabe
    /// comprometido (es su cuenta la que fuerza la petición). Los Tenants pedidos los
    /// elige quien envía la petición, así que solo van a la evidencia: si fueran los
    /// afectados, cualquiera podría hacer que un aviso de violación apuntara a Tenants
    /// ajenos con solo pedirlos.
    /// </remarks>
    public async Task AccesoAOtroTenantRechazadoAsync(Guid usuarioId, Guid tenantOrigenId, Guid tenantObjetivoId, CancellationToken ct = default)
    {
        var o = opciones.Value;
        var sujeto = SujetoUsuario(usuarioId);
        var ahora = reloj.GetUtcNow().UtcDateTime;
        foreach (var deteccion in _rechazosOtroTenant.Sumar(
                     sujeto, 1, o.UmbralRechazosOtroTenant, o.VentanaRechazosOtroTenant, ahora, tenantObjetivoId))
        {
            await RegistrarAsync(
                SenalIncidenteSeguridad.AccesoRepetidoAOtroTenant, sujeto,
                () =>
                {
                    var evidencia = EvidenciaDeVentana(
                            deteccion, "rechazos_en_ventana", o.VentanaRechazosOtroTenant, o.UmbralRechazosOtroTenant)
                        .Con("usuario_id", usuarioId)
                        .Con("tenant_origen_id", tenantOrigenId);
                    return ([tenantOrigenId], ConLista(evidencia, "tenants_objetivo_ids", deteccion.Etiquetas));
                },
                alFallar: () => _rechazosOtroTenant.RegistroFallido(sujeto, deteccion, ReintentarDesde()));
        }
    }

    private async Task ExtraccionAsync(
        VentanaDeslizantePorSujeto ventana, string claveRecuento, int umbral,
        Guid actorRealUsuarioId, Guid? tenantId, int peso)
    {
        var o = opciones.Value;
        var sujeto = SujetoUsuario(actorRealUsuarioId);
        foreach (var deteccion in ventana.Sumar(sujeto, peso, umbral, o.VentanaExtraccion, reloj.GetUtcNow().UtcDateTime, tenantId))
        {
            await RegistrarAsync(
                SenalIncidenteSeguridad.ExtraccionMasiva, sujeto,
                () =>
                {
                    var evidencia = EvidenciaDeVentana(deteccion, claveRecuento, o.VentanaExtraccion, umbral)
                        .Con("usuario_id", actorRealUsuarioId);
                    if (!deteccion.EsPrimera)
                        evidencia.Con("continua_deteccion_anterior", true);
                    if (deteccion.PrimerIncidenteId is { } primero)
                        evidencia.Con("primer_incidente_id", primero);
                    return (deteccion.Etiquetas, evidencia);
                },
                alFallar: () => ventana.RegistroFallido(sujeto, deteccion, ReintentarDesde()),
                decidirAlerta: resultado =>
                {
                    ventana.RegistroHecho(sujeto, deteccion, resultado.IncidenteId);
                    return _alertasExtraccion.Decidir(
                        sujeto, resultado, deteccion, reloj.GetUtcNow().UtcDateTime, o.VentanaDeduplicacion);
                });
        }
    }

    private static EvidenciaIncidenteSeguridad EvidenciaDeVentana(
        VentanaDeslizantePorSujeto.Deteccion deteccion, string claveRecuento, TimeSpan duracion, int umbral)
    {
        var evidencia = new EvidenciaIncidenteSeguridad()
            .Con(claveRecuento, deteccion.Suma)
            .Con("minutos_ventana", (long)duracion.TotalMinutes)
            .Con("umbral", (long)umbral)
            .Con("umbral_alcanzado_en_utc", deteccion.DetectadoEnUtc);
        if (deteccion.SumaEsMinima)
            evidencia.Con("recuento_es_minimo", true);
        return evidencia;
    }

    public void EncolarVencidas() => EncolarAplazadas(_alertasExtraccion.SacarVencidas(reloj.GetUtcNow().UtcDateTime));

    public void EncolarTodas() => EncolarAplazadas(_alertasExtraccion.SacarTodas(reloj.GetUtcNow().UtcDateTime));

    private void EncolarAplazadas(IReadOnlyList<Guid> incidentes)
    {
        foreach (var incidenteId in incidentes)
        {
            alerta.Encolar(incidenteId);
            logger.LogWarning("Encolada la alerta aplazada del incidente de seguridad sospechado {IncidenteId}.", incidenteId);
        }
    }

    /// <summary>Enfriamiento tras un registro fallido antes de reintentarlo.</summary>
    public static readonly TimeSpan EsperaTrasFallo = TimeSpan.FromSeconds(30);

    private DateTime ReintentarDesde() => reloj.GetUtcNow().UtcDateTime + EsperaTrasFallo;

    /// <summary>
    /// Pone una lista de Tenants en la evidencia sin pasar del tope de la función de
    /// registro: si hay más, guarda los primeros y el total.
    /// </summary>
    private static EvidenciaIncidenteSeguridad ConLista(EvidenciaIncidenteSeguridad evidencia, string clave, IReadOnlyCollection<Guid> valores)
    {
        evidencia.Con(clave, valores.Take(IncidenteSeguridadSospechado.MaximoTenantsAfectados));
        if (valores.Count > IncidenteSeguridadSospechado.MaximoTenantsAfectados)
            evidencia.Con(clave + "_total", (long)valores.Count);
        return evidencia;
    }

    /// <param name="construir">
    /// Tenants afectados y evidencia, construidos dentro del <c>try</c>: un fallo al
    /// armarlos tampoco puede romper la operación que disparó la señal.
    /// </param>
    /// <param name="alFallar">
    /// Qué hacer si el registro falla: devolver a la ventana lo que quedó sin registrar, para
    /// que una operación posterior lo reintente en vez de perder la señal o un Tenant afectado.
    /// </param>
    /// <param name="decidirAlerta">
    /// Si la detección ya registrada encola su alerta. Sin él, la encola un incidente nuevo.
    /// </param>
    private async Task RegistrarAsync(
        SenalIncidenteSeguridad senal, string sujeto,
        Func<(IReadOnlyCollection<Guid> Tenants, EvidenciaIncidenteSeguridad Evidencia)> construir,
        Action? alFallar,
        Func<IncidenteRegistrado, LimiteAlertasPorSujeto.Decision>? decidirAlerta = null)
    {
        IncidenteRegistrado resultado;
        try
        {
            var (tenants, evidencia) = construir();
            if (tenants.Count > IncidenteSeguridadSospechado.MaximoTenantsAfectados)
            {
                evidencia.Con("tenants_afectados_total", (long)tenants.Count);
                tenants = tenants.Take(IncidenteSeguridadSospechado.MaximoTenantsAfectados).ToList();
            }

            // Sin el token de la petición: abortar la petición no puede servir para que
            // la señal se pierda.
            resultado = await registro.RegistrarAsync(
                senal, sujeto, tenants, evidencia, opciones.Value.VentanaDeduplicacion, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Detectar no puede romper la operación que disparó la señal. El error
            // llega a Sentry por el log, que es el segundo camino hacia la guardia.
            alFallar?.Invoke();
            logger.LogError(
                "No se pudo registrar el incidente de seguridad de la señal {Senal}. {Diagnostico}",
                senal, DiagnosticoExcepcion.Describir(ex));
            return;
        }

        // Fuera del try: el incidente ya está registrado, y devolverlo a la ventana por un
        // fallo de aquí haría que el reintento lo agrupara sin volver a encolar la alerta.
        // Encolar no lanza (contrato de IAlertaIncidenteSeguridad).
        var decision = decidirAlerta?.Invoke(resultado) ?? new LimiteAlertasPorSujeto.Decision(resultado.EsNuevo, 0);
        if (decision.Alertar)
        {
            logger.LogWarning("Incidente de seguridad sospechado {IncidenteId} abierto por la señal {Senal}.", resultado.IncidenteId, senal);
            if (decision.SinAlertaPropia > 0)
            {
                logger.LogWarning(
                    "Otros {SinAlertaPropia} incidentes de seguridad del mismo sujeto que {IncidenteId} siguen sin alerta propia.",
                    decision.SinAlertaPropia, resultado.IncidenteId);
            }
            alerta.Encolar(resultado.IncidenteId);
        }
        else if (resultado.EsNuevo)
        {
            logger.LogWarning(
                "Incidente de seguridad sospechado {IncidenteId} registrado con la alerta aplazada: amplía una detección de la señal {Senal} que ya alertó hace poco.",
                resultado.IncidenteId, senal);
        }
        else
        {
            logger.LogInformation("La señal {Senal} se agrupa en el incidente de seguridad abierto {IncidenteId}.", senal, resultado.IncidenteId);
        }
    }
}

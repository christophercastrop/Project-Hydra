using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;

/// <summary>El estado de un Trabajador para entrar hoy en el Centro (pestaña «Aptos hoy»).</summary>
public enum EstadoAptitudInbound
{
    Apto = 0,

    /// <summary>Un requisito que bloquea está vencido pero dentro de su tolerancia: puede entrar (Q-10).</summary>
    EnTolerancia = 1,

    NoApto = 2,
}

/// <summary>Por qué se impide la entrada. Nunca lleva contenido clínico.</summary>
public enum CausaNoAptitudInbound
{
    /// <summary>No hay ninguna evidencia Aceptada de ese tipo de documento para ese sujeto.</summary>
    SinDocumentoValidado = 1,

    /// <summary>La evidencia está vencida y fuera de tolerancia.</summary>
    Vencido = 2,

    /// <summary>El requisito toma el vencimiento del documento y la evidencia no lo trae: no se puede dar por vigente.</summary>
    SinFechaDeVencimiento = 3,

    /// <summary>
    /// Un requisito cuyo tipo de documento revela salud (art. 9 RGPD) no se acredita, sea cual sea la causa: sin documento,
    /// vencido, sin fecha o con un «No apto» transcrito. Es la única causa que sale para esos requisitos, y sin fecha, para que
    /// la causa no delate la conclusión médica (decisión del 2026-11-13: el certificado de aptitud solo dice «vencido»).
    /// </summary>
    NoAcreditado = 4,

    // Solo en las vistas de hoy. El historial conserva SinDocumentoValidado, también durante el relevo de versiones.
    Rechazado = 5,
    PendienteDeSubir = 6,
    RequiereReemision = 7,
}

/// <summary>A quién se le pide el requisito que bloquea o vence.</summary>
public enum SujetoDelRequisitoInbound
{
    Trabajador = 1,
    EmpresaContratista = 2,
}

/// <summary>
/// Una fila de «Aptos hoy». Lleva el nombre del requisito que bloquea o vence y, como mucho, una fecha: no existe campo para
/// la conclusión médica, su motivo ni el archivo (en la aptitud médica solo se muestra el nombre del requisito).
/// </summary>
/// <param name="TrabajadorId">El Trabajador en el Tenant de la Empresa contratista (sin FK), tal como lo copió la evidencia.</param>
/// <param name="Requisito">
/// Con <see cref="EstadoAptitudInbound.NoApto"/> y <see cref="EstadoAptitudInbound.EnTolerancia"/>, el requisito que bloquea o
/// que está en tolerancia. Es nulo con <see cref="EstadoAptitudInbound.Apto"/> o si solo bloquea la credencial de acceso.
/// </param>
/// <param name="FechaVencimiento">
/// El vencimiento del requisito citado; con <see cref="EstadoAptitudInbound.Apto"/>, el próximo vencimiento de lo que bloquea.
/// Nulo en un requisito que revela salud y no se acredita (<see cref="CausaNoAptitudInbound.NoAcreditado"/>).
/// </param>
/// <param name="EmpresasContratistaIds">
/// Todas las Empresas contratistas de las participaciones vigentes por las que el Trabajador cuenta en el Centro, la de <paramref name="EmpresaContratistaId"/>
/// incluida: el Trabajador sale en una sola fila, con el mejor estado de sus contratos, y el filtro por Empresa contratista lo encuentra
/// por cualquiera de ellas. Solo ids de Empresa, que la proyección restringida ya muestra.
/// </param>
/// <remarks>
/// Proyección completa (con requisito, sujeto, causa y fecha) solo para quien tiene <see cref="CapacidadInbound.ValidarInbound"/>,
/// el Gestor CAE (DECISION_LOG del 2026-11-14, duda 6). Para los demás roles con <see cref="CapacidadInbound.LeerInbound"/>,
/// Consulta incluido, la proyección restringida: nombre, DNI parcial, Empresa contratista y apto o no apto («en tolerancia» cuenta
/// como apto, Q-10), con tipo de contrato, requisito, sujeto, causa y fecha a null y <c>ProyeccionCompleta</c> a false.
/// </remarks>
public record AptoHoyDto(
    Guid TrabajadorId,
    string Nombre,
    string? DocumentoIdentidad,
    Guid ContratoAccesoId,
    Guid EmpresaContratistaId,
    TipoContratoAcceso? TipoContrato,
    EstadoAptitudInbound Estado,
    string? Requisito,
    SujetoDelRequisitoInbound? SujetoDelRequisito,
    CausaNoAptitudInbound? Causa,
    DateOnly? FechaVencimiento,
    bool ProyeccionCompleta = true,
    IReadOnlyList<Guid>? EmpresasContratistaIds = null);

/// <summary>
/// El DNI parcial de «Aptos hoy»: los cuatro últimos caracteres, como el del Importador. Aplicarlo dos veces da lo mismo. Vive
/// aquí porque Inbound no depende de las pantallas de Outbound (ratchet Modulos-Inbound-a-Outbound, cerrado).
/// </summary>
public static class DniParcialAptosHoy
{
    public static string Enmascarar(string? documento)
    {
        var limpio = documento?.Trim();
        return string.IsNullOrEmpty(limpio) ? string.Empty : limpio.Length <= 4 ? "****" : "****" + limpio[^4..];
    }
}

/// <summary>
/// «Aptos hoy» del Centro: el estado de cada Trabajador con evidencia Aceptada y asignación individual confirmada y vigente
/// en el día de negocio de hoy (<see cref="DiaDeNegocio.Hoy()"/>). Un Centro dado de baja no tiene Aptos hoy: devuelve la lista vacía.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerAptosHoyDelCentroQuery(Guid CentroId) : IRequest<IReadOnlyList<AptoHoyDto>>
{
    internal DateOnly? DiaImpresion { get; init; }
}

/// <summary>
/// Lee contratos, evidencias, plantillas y tipos de documento propios del Tenant TCE con RLS y una proyección de asignaciones
/// individuales limitada a los identificadores del Trabajador, contrato y Centro del Tenant TCE firmado. Un contrato que la
/// Asignación de Cartera del actor no deja ver (<see cref="ContratoAccesoAutorizacion.VisibleAsync"/>), un Centro fuera de su
/// alcance o un usuario de portal dan una lista vacía, sin decir cuál de las condiciones falla.
///
/// <para>
/// <b>Regla.</b> Cuenta el contrato de acceso Activo y vigente hoy en el Centro, y dentro de él cada Tenant TEC por su
/// participación vigente hoy (IN-44, parte 2c1; DECISION_LOG 2026-12-02, D1 y D3:
/// <see cref="ContratoAcceso.ParticipacionVigenteDe"/>): empezada y Activa, o Retirada con hoy anterior a su retirada; la
/// Anulada, nunca. Las evidencias de un Tenant TEC sin participación vigente en el contrato no dan fila ni acreditan nada, aunque
/// otra participación del mismo contrato siga activa, y un contrato sin ninguna participación vigente y vinculada no cuenta.
/// La Empresa contratista de la fila es la de esa participación. Cada Trabajador requiere una asignación individual confirmada
/// y vigente del mismo Tenant TEC, contrato y Centro y una evidencia Aceptada propia para acreditar su identidad.
/// Un contrato del Centro donde está asignado y no tiene ninguna Aceptada no lo acredita ni lo bloquea, salvo por un «No apto». Por cada requisito activo que bloquea
/// con los valores de ese contrato (resueltos por <see cref="ResolucionRequisitosPorCapas"/>, B-15: las capas que alcanzan a
/// ese contrato, que son la plantilla del Centro, las exigencias de su Cliente empresarial (nunca las de otro Cliente empresarial con contrato en el mismo Centro, CA-1), las plantillas de sus Actividades y
/// las de sus riesgos Validados; en la Empresa contratista, <c>SePideA</c> con el país del contrato, y sin país se pide todo; los
/// ajustes «Modificar», que sustituyen los valores de su nivel y en un N1 solo endurecen, e «Incluir», que añaden un nivel N3;
/// un requisito por tipo de documento y sujeto, sin los niveles con «No aplica» vigente): hay una evidencia Aceptada del mismo
/// tipo de documento o de una equivalencia activa si ambos tipos siguen sin archivar (IN-07). Si está vigente, Apto.
/// Si venció dentro de la tolerancia del nivel y la admiten tanto el tipo propio como el que acredita, EnTolerancia
/// (Q-10, R-6, <see cref="RequisitoPlantilla.ToleranciaEfectiva"/>). En otro caso, NoApto. Si un tipo que acredita revela
/// salud, ningún nivel admite tolerancia. Al archivar cualquiera de los dos tipos, la equivalencia activa solo conserva
/// el bloqueo por un «No apto» vigente. Si ese equivalente revela salud, se ocultan la causa concreta y la fecha de todo
/// NoApto sin quitar la tolerancia ni la fecha al documento que acredita. La regla completa vive en
/// <see cref="ValoradorRequisitoInbound"/>, que comparte con el informe de cumplimiento, de modo que los dos cuentan lo mismo.
/// Con «Fija N meses» el vencimiento es el más temprano entre la emisión más N meses y la fecha del documento (D4); con
/// «Sin vencimiento» vale la fecha del documento si la trae y, si no, la evidencia no vence. En un requisito que revela salud
/// la causa de un NoApto es siempre <see cref="CausaNoAptitudInbound.NoAcreditado"/>, sin fecha (art. 9 RGPD).
/// Un requisito de la Empresa contratista que bloquea y falla deja NoApto a todos sus Trabajadores (D3). Un Trabajador es Apto
/// solo si todo lo que bloquea, suyo y de su Empresa, es Apto o EnTolerancia.
/// </para>
///
/// <para>
/// <b>Huecos declarados.</b> (1) Solo aparecen los Trabajadores con alguna evidencia Aceptada en un contrato que cuenta.
/// (2) Retirar con fecha un ajuste o una Actividad del contrato (B15b-5, decisión del 2026-12-05) solo se lee: no cuenta un ajuste
/// anulado ni una Actividad que no vale hoy en el contrato (anulada, cerrada antes de hoy o que empieza después); el
/// criterio de un «Incluir» no decide lo que se exige y no se lee aquí; su ámbito tampoco, ni el de un requisito de plantilla, pero sí
/// desde cuándo cuenta lo aceptado (<c>NivelExigido.AceptadaDesdeUtc</c>). (3) En el Trabajador ni la
/// máscara de tipos de contratación ni <c>SePideA</c> se evalúan aquí: el Tenant TCE no conoce su modelo de contratación
/// y exige todas las modalidades hasta el piloto o un caso real de ETT o Trabajador extranjero (B15b-8).
/// La pantalla Requerimientos del Tenant TEC (<c>ObtenerRequerimientosTecQuery</c>) sí aplica la máscara al Trabajador.
/// (4) Los requisitos de vehículo o máquina no entran. (5) Con el mismo tipo de documento en varias
/// capas del contrato, sale un solo requisito («Cubre N niveles»): cada nivel se evalúa con su vigencia y su tolerancia y manda el que peor está
/// (DECISION_LOG 2026-11-14; Q13). Un «No aplica» vigente quita su nivel también ante un «No apto» ajeno (Q12: un requisito
/// obligatorio con «No aplica» deja de bloquear). (6) Un requisito que toma el vencimiento del documento y
/// una evidencia sin fecha no se da por vigente. (7) Una evidencia médica que transcribe «No apto» no acredita el requisito y,
/// mientras esté Aceptada y vigente (su vencimiento, sin tolerancia; sin fecha que la caduque, se da por vigente), bloquea
/// (decisión del 2026-11-17, P3 punto 2) hasta que se valide un «Apto» del mismo tipo, con o sin restricciones, emitido después y
/// vigente («el nuevo manda», decisión del 2026-12-26; <see cref="ValoradorRequisitoInbound.EstaRelevado"/>). El «Apto» de otro
/// contrato del Centro levanta el bloqueo, pero no acredita en el que pide el certificado. Caducada, deja de bloquear,
/// pero si su tipo acredita, con el «No apto» Aceptado, vigente o caducado, solo acredita un apto emitido después (el anterior o
/// el emitido el mismo día no revive). Esta última regla, la lectura de los «No apto» de todos los contratos del Centro y la
/// proyección restringida de abajo son una lectura que falla cerrado de la decisión del 2026-11-17, tomada por la
/// subcoordinadora de Inbound ese día tras la revisión de la PR #2329; si Chris la entiende de otro modo, se corrige aquí. El «No apto» vigente es de la
/// persona: bloquea aunque ningún contrato que cuenta pida ese tipo, o lo pida sin bloquear. No bloquea el de otro Cliente empresarial
/// (decisión del 2026-12-05), el que solo contaba por una equivalencia ya retirada (decisión del 2026-12-13) ni, si uno
/// de los contratos que cuentan para la persona tiene «No aplica» sobre el certificado (Q12), por ninguno que no lo exija. Si el contrato
/// no fija su vigencia, cuenta la del contrato donde se presentó, hoy o el último día en que lo pidió; si no la hay, la última que fijó el
/// propio contrato y, si nadie lo pidió, la fecha del documento. Si se desconoce cuándo se añadió un requisito, se calcula el bloqueo
/// con él y sin él. Basta que bloquee en un caso, salvo si un «Apto» posterior levanta el bloqueo contando el requisito.
/// En ese caso también lo levanta sin él (<see cref="ExigenciasDelCentro.BloqueaSinExigirlo"/>). El corte de los aptos anteriores
/// solo se mira donde el contrato pide el tipo. (7 bis) El «No apto» se lee de las evidencias del mismo Trabajador
/// (<c>TrabajadorOrigenId</c>) en todos los contratos de acceso del Centro que el actor ve, sea cual sea su estado (los que
/// cuentan y los Suspendido, Finalizado, Cancelado, no vigentes hoy o sin participación vigente y vinculada), con el mismo contexto y la misma RLS del Tenant del
/// Cliente empresarial, y se suma como ajeno a cada contrato para el bloqueo y para el corte de la regla anterior: un «No apto»
/// de un contrato que cuenta también evalúa a los demás del Trabajador (si no, un apto anterior a ese «No apto» revivía en otro contrato). De los contratos que no cuentan no sale ninguna fila ni ninguna acreditación positiva, y el
/// Trabajador sin evidencia Aceptada en un contrato que cuenta sigue sin aparecer (hueco 1). Un «No apto» de un contrato que la
/// Asignación de Cartera del actor no deja ver no se lee (no se cambia la autorización). (8) Cada evidencia es de un
/// contrato: un Trabajador en dos contratos se evalúa en cada uno y sale una sola vez, con el mejor de sus
/// estados: basta con estar en regla en uno, sin sumar requisitos de varios (decisión del 2026-12-26, que sustituye a la del 2026-11-17, P3 punto 4). Un «No apto»
/// vigente en el Centro y una credencial por reemitir siguen bloqueando: son de la persona, no del contrato. La fila lleva en <see cref="AptoHoyDto.EmpresasContratistaIds"/> todas sus
/// Empresas (solo las de las participaciones vigentes de los contratos que cuentan). Cita, además, el contrato y la Empresa contratista de donde sale el
/// estado, con dos propiedades a la vez: (a) con el mismo estado en varios contratos gana la fila cuyo estado procede de las
/// evidencias propias de su contrato (y no de un «No apto» ajeno) y, si no hay ninguna así o hay varias, la del contrato más
/// reciente; (b) si el estado de la fila procede de un «No apto» de otro contrato, la proyección completa cita el contrato que
/// lo tiene (el vigente que bloquea o, si es por el corte, el de emisión más reciente), con su Empresa e identidad, salvo que
/// ese contrato no cuente o el Tenant TEC del Trabajador no tenga en él participación vigente (no tiene fila ni Empresa en el
/// listado). En la proyección restringida la fila cita, en cambio, el
/// contrato, la Empresa y la identidad (nombre y DNI parcial) del contrato más reciente que
/// cuenta. (9) En una fila Apto de
/// la proyección completa, el próximo vencimiento puede ser el del certificado de aptitud (una revisión anticipada que fija el médico); solo lo ve quien tiene
/// <see cref="CapacidadInbound.ValidarInbound"/>, que ya puede leer la conclusión en las evidencias. (10) <c>SePideA</c> en
/// los requisitos de la Empresa contratista se lee con <see cref="ContratoAcceso.PaisEmpresaContratista"/>: el país es el del
/// contrato, no el de cada Empresa contratista participante, aunque desde IN-44 un contrato puede tener varias participaciones
/// y la Empresa se valora por participación. Hoy no es reproducible, porque solo se copia el vínculo de
/// <see cref="ContratoAcceso.EmpresaContratistaId"/>; hay que resolverlo antes de abrir la segunda vinculación.
/// </para>
/// </summary>
public class ObtenerAptosHoyDelCentroQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerAptosHoyDelCentroQuery, IReadOnlyList<AptoHoyDto>>
{
    public async Task<IReadOnlyList<AptoHoyDto>> Handle(ObtenerAptosHoyDelCentroQuery request, CancellationToken cancellationToken)
    {
        // B-03: la misma puerta que el listado de contratos de acceso; sin ella el papel Outbound en el lado del Tenant TCE,
        // una Sesión Privilegiada sin rol o un usuario de portal leerían evidencias que Inbound les niega.
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return [];
        // Duda 6 (DECISION_LOG del 2026-11-14): fuera del Gestor CAE, nunca el motivo. La proyección completa pide Validar.
        var completa = request.DiaImpresion is null
            && await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken);

        // La evaluación (alcance del actor, contratos, requisitos y evidencias) vive en EvaluadorAptitudInbound, que también usa la
        // comprobación de credencial; aquí solo queda la autorización de la capacidad y la proyección por rol.
        var evaluador = new EvaluadorAptitudInbound(contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos);
        var evaluacion = await evaluador.EvaluarAsync(request.CentroId, null, cancellationToken, dia: request.DiaImpresion);

        // Con la valoración ya hecha: así tampoco cuenta el Centro que se da de baja mientras se valora.
        if (!await contratosContext.CentrosVigentes.AnyAsync(c => c == request.CentroId, cancellationToken))
            return [];

        // La restricción va antes de ordenar: el orden no puede delatar un «en tolerancia» que la proyección restringida oculta.
        return evaluacion.Trabajadores
            .Select(x => completa
                ? CitarElContratoDelNoApto(x.Dto, x.ContratoOrigenAjenoId, evaluacion)
                : Restringida(
                    x.Dto, x.ContratoMasReciente, evaluacion.EmpresasContratistas[(x.Dto.TrabajadorId, x.ContratoMasReciente.Id)],
                    x.IdentidadMasReciente))
            .OrderByDescending(f => f.Estado).ThenBy(f => f.Nombre, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.TrabajadorId)
            .ToList();
    }

    /// <summary>
    /// Proyección completa: si el estado de la fila depende de un «No apto» de otro contrato (la fila salió de un contrato cuyas
    /// evidencias propias no lo dan), cita el contrato, la Empresa contratista y la identidad del contrato que tiene ese «No apto»,
    /// no el contrato que solo lo sufre. Si ese contrato no cuenta (Suspendido, Finalizado...), o cuenta pero el Tenant TEC del
    /// Trabajador no tiene hoy en él una participación vigente (IN-44, parte 2c1), no se cita: no tiene fila ni Empresa en el
    /// listado, y la fila se queda con el contrato que la produjo.
    /// </summary>
    internal static AptoHoyDto CitarElContratoDelNoApto(
        AptoHoyDto fila, Guid? contratoOrigenId, EvaluacionAptitudCentro evaluacion)
    {
        if (contratoOrigenId is not { } origen
            || !evaluacion.ContratosPorId.TryGetValue(origen, out var citado)
            || !evaluacion.Identidades.TryGetValue((fila.TrabajadorId, origen), out var identidad)
            || !evaluacion.EmpresasContratistas.TryGetValue((fila.TrabajadorId, origen), out var empresaCitada))
            return fila;

        return fila with
        {
            ContratoAccesoId = citado.Id,
            EmpresaContratistaId = empresaCitada,
            TipoContrato = citado.Tipo,
            Nombre = identidad.SujetoNombre,
            DocumentoIdentidad = identidad.SujetoDocumentoIdentidad,
        };
    }

    /// <summary>
    /// La proyección para quien no tiene <see cref="CapacidadInbound.ValidarInbound"/>: nombre, DNI parcial, Empresa contratista
    /// y apto o no apto. Sin tipo de contrato, requisito, sujeto, causa ni fecha; «en tolerancia» cuenta como apto (Q-10). La fila
    /// cita el contrato, la Empresa contratista y la identidad (nombre y documento) del contrato más reciente que cuenta, no los del
    /// contrato que da el estado: citar estos delataría en qué contrato está el «en tolerancia» o el motivo (decisión del 2026-11-17,
    /// P3, puntos 5 y revisión de la ronda 6).
    /// </summary>
    private static AptoHoyDto Restringida(AptoHoyDto fila, ContratoAcceso masReciente, Guid empresaId, IEvidenciaValorable identidad) => fila with
    {
        ContratoAccesoId = masReciente.Id,
        EmpresaContratistaId = empresaId,
        Nombre = identidad.SujetoNombre,
        DocumentoIdentidad = DniParcialAptosHoy.Enmascarar(identidad.SujetoDocumentoIdentidad),
        TipoContrato = null,
        ProyeccionCompleta = false,
        Estado = fila.Estado == EstadoAptitudInbound.NoApto ? EstadoAptitudInbound.NoApto : EstadoAptitudInbound.Apto,
        Requisito = null,
        SujetoDelRequisito = null,
        Causa = null,
        FechaVencimiento = null,
    };
}

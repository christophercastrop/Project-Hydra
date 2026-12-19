using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Aprovisionamiento = CaeManager.Infrastructure.Persistence.Seed.DelegacionDemoSeeder;

namespace CaeManager.Infrastructure.Persistence.Seed;

/// <summary>
/// Siembra de <b>Development</b> del control de acceso físico de Inbound (plan de control de acceso físico, AF-09), encima de
/// la de <see cref="InboundDemoSeeder"/>: deja listo, para el primer recorrido E2E, el estado que en el producto produce el
/// Gestor CAE del Tenant TCE. Es un lote aparte porque la siembra Inbound deja a propósito sin evidencias, credenciales ni
/// portería a quien la revisa pantalla a pantalla.
///
/// <list type="bullet">
/// <item>Un Usuario del Tenant TCE con el rol «Control de acceso» y el Centro de Zaragoza asignado: la portería.</item>
/// <item>Completa las evidencias que faltan sin alterar decisiones previas para los cuatro requisitos que bloquean en ese Centro (la aptitud y la formación del primer
/// Trabajador del Tenant TEC Montajes Moncayo, y el seguro y la Seguridad Social de su Empresa contratista), con la procedencia
/// que les da <c>RegistrarEvidenciaInboundCommand</c>: contrato Activo, amparo del contrato, Documento original y sus fechas.
/// Cada una lleva su copia, un PDF ficticio (<see cref="InboundDemoPdf"/>) guardado en el almacén del Tenant TCE con su huella.
/// Hueco de demo conocido: el original de la Seguridad
/// Social del Tenant TEC se corrige a emisión reciente solo si falta su evidencia, para que el recorrido inicial parta de verde.</item>
/// <item>La credencial de ese Trabajador, emitida por la Gestora CAE.</item>
/// </list>
///
/// <para>
/// <b>Inerte por defecto.</b> Corre solo con <see cref="ClaveConfiguracion"/> además de <see cref="InboundDemoSeeder.ClaveConfiguracion"/>
/// y únicamente en Development: comparte la contraseña pública de la demo. Idempotente: si el Tenant TCE ya tiene la credencial
/// de ese Trabajador, no escribe nada. Antes de escribir exige en el Tenant TCE un contrato activo y vigente, Participaciones
/// vigentes vinculadas solo al Tenant TEC de la demo y la línea Inbound vigente. En el Tenant TEC comprueba la lectura para ese
/// Trabajador (consentimiento sin revocar, ninguna revocación, confirmación Confirmado y asignación vigente y Confirmada por el
/// Tenant TCE al contrato y a su Centro): por eso corre después de <see cref="ConfirmacionAsignacionesDemoSeeder"/>. Cada escritura va en el ámbito del Tenant que la posee: la comprobación de la lectura de B-09a2, la lectura de los Documentos originales y la corrección de vigencia del original de la Seguridad Social, en el Tenant TEC, y todo lo demás en el Tenant TCE. No toca RLS ni autorización.
/// </para>
/// </summary>
public static class AccesoFisicoDemoSeeder
{
    public const string ClaveConfiguracion = "DatosPrueba:Inbound:AccesoFisico";

    public const string EmailPorteriaTce = "porteria.deltasur.inbound@caemanager.local";

    /// <summary>El Trabajador de la credencial: el primero del Tenant TEC Montajes Moncayo.</summary>
    public const string NombreTrabajador = "Laura Gimeno Royo";

    private const string AptitudMedica = "Certificado de aptitud médica";
    private const string FormacionArt19 = "Formación PRL del puesto";
    private const string CorrienteSeguridadSocial = "Certificado de estar al corriente con la Seguridad Social";
    private const string SeguroResponsabilidadCivil = "Seguro de Responsabilidad Civil";

    /// <summary>El tipo de la evidencia que el recorrido hace vencer: sin tolerancia, así que el Trabajador pasa a rojo.</summary>
    public const string TipoQueVence = SeguroResponsabilidadCivil;

    public static bool EstaActiva(IConfiguration configuration) =>
        InboundDemoSeeder.EstaActiva(configuration) && configuration.GetValue<bool>(ClaveConfiguracion);

    public static async Task SeedAsync(
        CaeManagerDbContext db,
        UserManager<ApplicationUser> userManager,
        IFileStorageService almacen,
        IConfiguration configuration,
        IHostEnvironment entorno,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (!EstaActiva(configuration))
            return;

        if (!entorno.IsDevelopment())
            throw new InvalidOperationException(
                $"{ClaveConfiguracion} solo puede activarse en Development (entorno actual: {entorno.EnvironmentName}): " +
                "siembra una portería con la contraseña pública de la demo local (CredencialesDemo).");

        var tenants = await db.Tenants
            .Where(t => (t.Nombre == InboundDemoSeeder.NombreTenantTce || t.Nombre == InboundDemoSeeder.NombreTenantMoncayo)
                        && t.DatosDemoCompletadosEnUtc != null)
            .ToDictionaryAsync(t => t.Nombre, t => t.Id, cancellationToken);
        if (!tenants.TryGetValue(InboundDemoSeeder.NombreTenantTce, out var tceId)
            || !tenants.TryGetValue(InboundDemoSeeder.NombreTenantMoncayo, out var tecId))
        {
            logger.LogWarning("La siembra de acceso físico no encuentra los Tenants de la siembra Inbound: no escribe nada.");
            return;
        }

        var dni = DatosPruebaSeeder.GenerarDniValido(63_100_000);
        var hoy = DiaDeNegocio.Hoy();

        // ── Tenant TCE: ya sembrado, el contrato de Moncayo y los tipos de documento de sus plantillas ──────────────
        Guid contratoId, centroContratoId;
        Dictionary<string, Guid> tiposTce;
        HashSet<Guid> documentosConEvidencia;
        ApplicationUser gestora;
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            if (await db.CredencialesAcceso.AnyAsync(c => c.TenantOrigenId == tecId, cancellationToken))
            {
                logger.LogInformation("La siembra de acceso físico no escribe nada: el Tenant TCE ya tiene credenciales del Tenant TEC.");
                return;
            }

            // La búsqueda por correo va dentro del ámbito: la política de lectura de las cuentas exige un Tenant en la sesión.
            gestora = await userManager.FindByEmailAsync(InboundDemoSeeder.EmailGestoraTce)
                      ?? throw new InvalidOperationException("La siembra de acceso físico no encuentra a la Gestora CAE de la siembra Inbound.");

            // La parte de B-09a2 del Tenant TCE se comprueba antes de leer o corregir originales en el Tenant TEC.
            var contrato = await db.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones)
                .SingleAsync(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoActivo && c.TenantContratistaId == tecId, cancellationToken);
            if (contrato.Estado != EstadoContratoAcceso.Activo || contrato.FechaCierreReal != null || !contrato.VigenteEn(hoy))
                throw new InvalidOperationException("El contrato de acceso no está activo y vigente hoy. La siembra de acceso físico no escribe nada.");

            var vinculados = contrato.Participaciones
                .Where(p => p.TenantContratistaId != null && p.VigenteEn(hoy))
                .Select(p => p.TenantContratistaId)
                .Distinct().ToList();
            if (vinculados.Count != 1 || vinculados[0] != tecId)
                throw new InvalidOperationException(
                    "El contrato de acceso no tiene una participación vigente vinculada solo al Tenant TEC de la demo. " +
                    "La siembra de acceso físico no escribe nada.");
            if (!await LineaInboundVigenteQueryHandler.TieneLineaVigenteAsync(db, tceId, DateTime.UtcNow, cancellationToken))
                throw new InvalidOperationException("El Tenant TCE no tiene la línea Inbound vigente. La siembra de acceso físico no escribe nada.");

            (contratoId, centroContratoId) = (contrato.Id, contrato.CentroId);
            // La unicidad es por contrato y Documento original, también si la Gestora CAE rechazó la evidencia.
            documentosConEvidencia = await db.EvidenciasInbound
                .Where(e => e.ContratoAccesoId == contratoId)
                .Select(e => e.DocumentoOrigenId)
                .ToHashSetAsync(cancellationToken);
            tiposTce = await db.TiposDocumento.ToDictionaryAsync(t => t.Nombre, t => t.Id, cancellationToken);
            db.ChangeTracker.Clear();
        }

        // ── Tenant TEC: la lectura del Tenant TCE y los Documentos originales ────────────────────────────────────────
        // Antes de crear evidencias, la lectura de B-09a2 que el producto exigiría para leer los originales: el consentimiento
        // único sin revocar, ninguna revocación sin restablecer, la confirmación del Tenant TCE en estado Confirmado y la
        // asignación vigente y Confirmada del Trabajador al contrato y a su Centro. El amparo de cada evidencia es el id
        // del propio contrato, como en el producto desde B-09a2: la autorización M1 ya no da lectura y no ampara ninguna evidencia.
        Guid trabajadorId;
        List<(string Tipo, Guid DocumentoId, DateOnly Emision, DateOnly? Vencimiento, bool DeTrabajador)> originales;
        using (AmbitoTenantExplicito.Establecer(tecId))
        {
            trabajadorId = await db.Trabajadores.Where(t => t.Dni == dni).Select(t => t.Id).SingleAsync(cancellationToken);
            var conLectura = await CredencialesDemoInboundAdministrativa.TrabajadoresConLecturaAsync(
                db, tceId, contratoId, centroContratoId, cancellationToken);
            if (!conLectura.Contains(trabajadorId))
                throw new InvalidOperationException(
                    $"{NombreTrabajador} no tiene una asignación vigente y Confirmada al contrato de acceso y a su Centro en el Tenant TEC: el producto " +
                    "no dejaría leer sus documentos. La siembra de acceso físico no escribe nada.");
            var tiposTec = await db.TiposDocumento.ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);
            var documentos = await db.Documentos
                .Operativos()
                .Where(d => d.TrabajadorId == trabajadorId || d.EmpresaId != null)
                .ToListAsync(cancellationToken);

            // El certificado de la Seguridad Social que el Tenant TEC siembra venció hace cinco días (en ámbar, dentro de la
            // tolerancia). El producto copia a la evidencia las fechas del original, así que para partir de verde se corrige el
            // propio original del Tenant TEC: emitido hace cinco días y con el vencimiento mensual automático de ese tipo (un mes desde la emisión, el que calcularía el producto; «Fija 1 mes» da la misma fecha). Es dato de demo de su Tenant propietario, escrito en su ámbito.
            var tipoSeguridadSocial = tiposTec.Single(t => t.Value == CorrienteSeguridadSocial).Key;
            var originalSeguridadSocial = documentos.Single(d => d.TipoDocumentoId == tipoSeguridadSocial && d.TrabajadorId == null);
            if (!documentosConEvidencia.Contains(originalSeguridadSocial.Id))
            {
                originalSeguridadSocial.CorregirVigencia(hoy.AddDays(-5), VigenciaDocumento.VenceEl(hoy.AddDays(-5).AddMonths(1)));
                await db.SaveChangesAsync(cancellationToken);
            }

            originales = documentos
                .Select(d => (Tipo: tiposTec[d.TipoDocumentoId], DocumentoId: d.Id, d.FechaEmision, d.FechaVencimiento,
                    DeTrabajador: d.TrabajadorId != null))
                .ToList();
            db.ChangeTracker.Clear();
        }

        // ── Tenant TCE: la cuenta de portería (como UsuarioAsync del lote Inbound), las evidencias y la credencial ───
        var credenciales = CredencialesDemo.Resolver(configuration, entorno);
        var porteria = await Aprovisionamiento.CrearUsuarioConsultoraAsync(
                           db, userManager, credenciales, logger, tceId, EmailPorteriaTce,
                           "Portería Logística Delta Sur (Inbound demo)", Roles.ControlAcceso, cancellationToken)
                       ?? throw new InvalidOperationException($"No se pudo sembrar el usuario de portería {EmailPorteriaTce}.");

        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            if ((await userManager.GetRolesAsync(porteria)).Count == 0)
            {
                var conRol = await userManager.AddToRoleAsync(porteria, Roles.ControlAcceso);
                if (!conRol.Succeeded)
                    throw new InvalidOperationException(
                        $"No se pudo asignar el rol de control de acceso a {EmailPorteriaTce}: " +
                        string.Join(", ", conRol.Errors.Select(e => e.Description)));
                if (!await db.AceptacionesTerminos.AnyAsync(a => a.UsuarioId == porteria.Id, cancellationToken))
                    await AceptacionTerminosSeedHelper.AceptarParaUsuarioDeSemillaAsync(db, porteria.Id, cancellationToken);
            }

            var zaragoza = await db.Centros.SingleAsync(c => c.Nombre == InboundDemoSeeder.CentroZaragoza, cancellationToken);
            if (!await db.UsuariosControlAccesoCentro.AnyAsync(a => a.UsuarioId == porteria.Id && a.CentroId == zaragoza.Id, cancellationToken))
                db.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(porteria.Id, zaragoza.Id));

            var ahora = DateTime.UtcNow;
            EvidenciaInbound.Procedencia Procedencia(Guid documentoId) => new(contratoId, tecId, documentoId, AutorizacionId: contratoId);
            var trabajador = new EvidenciaInbound.Sujeto(trabajadorId, NombreTrabajador, dni);
            var empresa = new EvidenciaInbound.Sujeto(null, InboundDemoSeeder.Moncayo, InboundDemoSeeder.CifDeTec(0));
            var copias = new List<string>();

            async Task RegistrarSiFaltaAsync(string tipo, EvidenciaInbound.Sujeto sujeto, bool soloConclusionAptitud = false)
            {
                var original = Original(originales, tipo, deTrabajador: sujeto.TrabajadorOrigenId != null);
                if (documentosConEvidencia.Contains(original.DocumentoId))
                    return;

                var contenido = InboundDemoPdf.Generar(InboundDemoPdf.TextoDe(soloConclusionAptitud));
                using var flujo = new MemoryStream(contenido, writable: false);
                var copia = await almacen.GuardarAsync(flujo, "documento.pdf", cancellationToken);
                copias.Add(copia);
                var archivo = new EvidenciaInbound.ArchivoCopiado(copia, Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant());

                db.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
                    Procedencia(original.DocumentoId), tiposTce[tipo], sujeto, original.Emision, original.Vencimiento,
                    soloConclusionAptitud, soloConclusionAptitud ? ConclusionAptitud.Apto : null,
                    archivo, gestora.Id, ahora));
            }

            try
            {
                await RegistrarSiFaltaAsync(AptitudMedica, trabajador, soloConclusionAptitud: true);
                await RegistrarSiFaltaAsync(FormacionArt19, trabajador);
                await RegistrarSiFaltaAsync(SeguroResponsabilidadCivil, empresa);
                await RegistrarSiFaltaAsync(CorrienteSeguridadSocial, empresa);

                db.CredencialesAcceso.Add(CredencialAcceso.Emitir(
                    new CredencialAcceso.Sujeto(tecId, trabajadorId, NombreTrabajador, dni), gestora.Id, ahora,
                    // Primera del Trabajador: la siembra solo llega aquí si el Tenant TEC no tiene ninguna credencial (arriba).
                    serieAnterior: null));

                await db.SaveChangesAsync(cancellationToken);
            }
            catch
            {
                // Sin fila que la referencie, la copia quedaría huérfana. No tapa el error original.
                foreach (var copia in copias)
                    try { await almacen.EliminarAsync(copia, CancellationToken.None); }
                    catch (Exception error) { logger.LogError(error, "No se pudo eliminar la copia de una evidencia sembrada que no llegó a guardarse."); }
                throw;
            }
            db.ChangeTracker.Clear();
        }

        // El log no lleva el correo ni el nombre: son datos personales (aunque sean de demo) y no hacen falta para diagnosticar.
        logger.LogInformation("Siembra de acceso físico lista: Usuario de portería y una credencial emitida.");
    }

    private static (Guid DocumentoId, DateOnly Emision, DateOnly? Vencimiento) Original(
        IEnumerable<(string Tipo, Guid DocumentoId, DateOnly Emision, DateOnly? Vencimiento, bool DeTrabajador)> originales,
        string tipo, bool deTrabajador)
    {
        var o = originales.Single(d => d.Tipo == tipo && d.DeTrabajador == deTrabajador);
        return (o.DocumentoId, o.Emision, o.Vencimiento);
    }
}

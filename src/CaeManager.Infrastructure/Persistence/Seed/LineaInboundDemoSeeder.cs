using CaeManager.Application.Common;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Comercial;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Persistence.Seed;

/// <summary>
/// La línea Inbound del Producto Contratado de dos Tenants TCE de demostración, el de <see cref="InboundDemoSeeder"/> y el de
/// <c>InboundVolumenSeeder</c>: la única fila de cada una de esas siembras que se escribe con el contexto de <b>bootstrap</b>
/// (rol propietario) y no con el de tráfico.
///
/// <para>
/// <b>Por qué con bootstrap</b> (decisión de Chris, DECISION_LOG 2026-11-16, «identidad de la siembra de la línea Inbound»):
/// en <c>ProductosContratados</c> cae_app_runtime y cae_app_soporte solo leen, y el único rol de la aplicación que inserta,
/// cae_app_aprovisionamiento, lo hace bajo una Sesión Privilegiada de Aprovisionamiento abierta por un Actor de Plataforma
/// TALVEG (<c>ContratarLineaInboundCommand</c>, B-04a). Una siembra de arranque no tiene esa sesión, así que se escribe como
/// la escriben los tests de integración: con el rol propietario y el Tenant del contexto. Sin esta fila, el gate DN-7 niega
/// al Tenant TCE toda lectura entre Tenants.
/// </para>
///
/// <para>
/// <b>Lo que acota la salida de RLS.</b> Cada Tenant tiene sus claves y sus caminos:
/// <list type="bullet">
/// <item>El Tenant TCE de la siembra Inbound (<see cref="SeedAsync"/> y <see cref="ContratarLineaAsync"/>): en el arranque,
/// solo en Development y con <c>DatosPrueba:Activo</c> y <see cref="InboundDemoSeeder.ClaveConfiguracion"/>; fuera de él, solo
/// por el modo de línea de órdenes de <see cref="InboundDemoAdministrativa"/>, que pide el entorno confirmado a mano y se
/// lanza con el servicio <c>migrador</c>, sin <c>DatosPrueba:Activo</c>. Esa vía no distingue staging de producción (ambos
/// arrancan como Production): solo la acota el entorno que confirma a mano quien la lanza, y si se confirmara contra
/// producción escribiría allí.</item>
/// <item>El Tenant TCE de la siembra de volumen (<see cref="SeedVolumenAsync"/>): solo el arranque de Development, con
/// <c>DatosPrueba:Activo</c> y <c>InboundVolumenSeeder.ClaveConfiguracion</c>; no tiene la vía administrativa.</item>
/// </list>
/// En todos los caminos, solo sobre el Tenant que esa siembra aprovisiona, localizado por su nombre y con el marcador de
/// datos de demo (un Tenant real que se llamara igual no se toca); una sola fila, la línea Inbound vigente, dentro del
/// <see cref="AmbitoTenantExplicito"/> de ese Tenant, que la sella; e idempotente: si el Tenant ya tiene una línea Inbound
/// vigente o dada de baja no escribe nada. Aparte de localizar el Tenant, no lee ni escribe ninguna otra tabla (salvo el
/// registro de auditoría que el interceptor añade a toda escritura) ni ningún otro Tenant.
/// </para>
///
/// <para>
/// <b>El segundo Tenant: el de la siembra de volumen</b> (decisión de Chris, DECISION_LOG 2026-12-05, opción (a); commit ea99f00
/// de Project-Hydra-Negocio): amplía la del 2026-11-16 a esa fila «con las mismas garantías: solo en Development, con el
/// marcador de demo y detrás de las dos claves de configuración». <see cref="SeedVolumenAsync"/> contrata, con
/// el mismo núcleo y el mismo acotamiento, la línea Inbound del Tenant TCE de <c>InboundVolumenSeeder</c>, y de nadie más: ni
/// sus Tenants TEC ni un Tenant que se le pase. A diferencia de la del Tenant TCE de la siembra Inbound, no tiene vía
/// administrativa: solo el arranque de Development, con <c>DatosPrueba:Activo</c> y
/// <c>DatosPrueba:InboundVolumen:Activo</c>, y solo sobre ese Tenant con su marcador de datos de demo. Faltando cualquiera de
/// las tres cosas, no escribe: sin las claves es inerte, fuera de Development lanza antes de leer nada y sin el marcador lanza
/// antes de escribir.
/// </para>
///
/// <para>
/// Las referencias a <see cref="InboundDemoSeeder"/> y a <c>InboundVolumenSeeder</c> son constantes, que se incrustan al
/// compilar: este tipo es del Núcleo (plano Comercial) y no depende de las siembras Inbound, que son Composición.
/// </para>
/// </summary>
public static class LineaInboundDemoSeeder
{
    /// <summary>Customer de Stripe de demostración del Pagador TALVEG: no existe en Stripe y nada lo cobra.</summary>
    public const string PagadorDemo = "cus_DemoInboundLogisticaDeltaSur";

    /// <summary>Customer de Stripe de demostración del Pagador TALVEG de la siembra de volumen: no existe en Stripe y nada lo cobra.</summary>
    public const string PagadorVolumen = "cus_DemoInboundVolumenNorte";

    public static async Task SeedAsync(
        CaeManagerDbContext dbContextBootstrap,
        IConfiguration configuration,
        IHostEnvironment entorno,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (!configuration.GetValue<bool>("DatosPrueba:Activo") || !configuration.GetValue<bool>(InboundDemoSeeder.ClaveConfiguracion))
            return;

        if (!entorno.IsDevelopment())
            throw new InvalidOperationException(
                $"{InboundDemoSeeder.ClaveConfiguracion} solo puede activarse en Development (entorno actual: {entorno.EnvironmentName}): " +
                "la línea Inbound de demostración se escribe con el rol propietario.");

        await ContratarLineaAsync(dbContextBootstrap, logger, cancellationToken);
    }

    /// <summary>
    /// La fila, SIN la guarda de Development: la llaman <see cref="SeedAsync"/>, después de su guarda, y la vía
    /// administrativa <see cref="InboundDemoAdministrativa"/>, solo desde su modo de línea de órdenes y con el contexto de
    /// bootstrap del servicio <c>migrador</c> (lo vigila <c>InboundDemoSoloDesdeElModoCliTests</c>). Mismo acotamiento en
    /// los dos caminos: solo el Tenant TCE con su marcador de demo, una fila, dentro de su ámbito e idempotente.
    /// </summary>
    internal static async Task ContratarLineaAsync(
        CaeManagerDbContext dbContextBootstrap, ILogger logger, CancellationToken cancellationToken) =>
        await ContratarLineaDeTenantAsync(
            dbContextBootstrap, InboundDemoSeeder.NombreTenantTce, PagadorDemo, "InboundDemoSeeder", logger, cancellationToken);

    /// <summary>
    /// La línea Inbound del Tenant TCE de la siembra de volumen (<c>InboundVolumenSeeder</c>), con la misma identidad de
    /// bootstrap y el mismo acotamiento que <see cref="SeedAsync"/>: solo ese Tenant, con su marcador de datos de demo, una fila,
    /// dentro de su ámbito e idempotente. Sin ella, la Gestora CAE del Tenant TCE de volumen no abre la cola (gate DN-7). Solo en
    /// el arranque de Development, con las dos claves de la siembra de volumen y después de ella, que crea el Tenant. No tiene
    /// vía administrativa ni núcleo sin guarda: la siembra de volumen nunca corre fuera de Development.
    /// </summary>
    public static async Task SeedVolumenAsync(
        CaeManagerDbContext dbContextBootstrap,
        IConfiguration configuration,
        IHostEnvironment entorno,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (!configuration.GetValue<bool>("DatosPrueba:Activo") || !configuration.GetValue<bool>(InboundVolumenSeeder.ClaveConfiguracion))
            return;

        if (!entorno.IsDevelopment())
            throw new InvalidOperationException(
                $"{InboundVolumenSeeder.ClaveConfiguracion} solo puede activarse en Development (entorno actual: {entorno.EnvironmentName}): " +
                "la línea Inbound de la siembra de volumen se escribe con el rol propietario.");

        await ContratarLineaDeTenantAsync(
            dbContextBootstrap, InboundVolumenSeeder.NombreTenantTce, PagadorVolumen, "InboundVolumenSeeder", logger, cancellationToken);
    }

    /// <summary>
    /// El núcleo común de las dos líneas: la única escritura del fichero (y su único <see cref="AmbitoTenantExplicito"/>), sobre
    /// el Tenant de ese nombre y solo si lleva el marcador de datos de demo. Es privado y sus dos llamadas pasan cada una la
    /// constante del nombre de su Tenant TCE (lo fija <c>LineaInboundDemoSoloSobreSusDosTenantsTests</c>): no hay forma de
    /// pedirle la línea de otro Tenant. <paramref name="siembraPrevia"/> es solo el nombre, para el mensaje, de la siembra que
    /// crea el Tenant antes.
    /// </summary>
    private static async Task ContratarLineaDeTenantAsync(
        CaeManagerDbContext dbContextBootstrap, string nombreTenantTce, string pagador, string siembraPrevia, ILogger logger,
        CancellationToken cancellationToken)
    {
        var tenant = await dbContextBootstrap.Tenants
            .Where(t => t.Nombre == nombreTenantTce)
            .Select(t => new { t.Id, t.DatosDemoCompletadosEnUtc })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException(
                $"La línea Inbound de demostración necesita el Tenant «{nombreTenantTce}», que siembra {siembraPrevia} antes.");

        if (tenant.DatosDemoCompletadosEnUtc is null)
            throw new InvalidOperationException(
                $"El Tenant «{nombreTenantTce}» no tiene el marcador de datos de demo: no se le contrata la línea Inbound.");

        using (AmbitoTenantExplicito.Establecer(tenant.Id))
        {
            // Cualquier línea Inbound, también una dada de baja: si un Actor de Plataforma la finalizó para revisar esa
            // pantalla, otro arranque no la vuelve a contratar por su cuenta.
            var yaContratada = await dbContextBootstrap.ProductosContratados.AnyAsync(
                p => p.TenantId == tenant.Id && p.Linea == LineaProductoContratado.Inbound, cancellationToken);
            if (yaContratada)
                return;

            // Vigente desde ayer: el gate DN-7 compara con el reloj de PostgreSQL, que en Docker o WSL puede ir por detrás del
            // de la aplicación; con un inicio de ahora mismo, la línea no valdría hasta que se pusieran de acuerdo.
            // Con la declaración «solo Inbound» (opción A', DECISION_LOG e496f33): el Tenant TCE de demostración no opera
            // Outbound, y con la declaración y sin línea Outbound TenantSoloInbound le cierra Outbound, como al Tenant TCE real.
            // Una fila ya sembrada antes de la columna queda en false y ese Tenant conserva Outbound hasta resembrar.
            var ahora = DateTime.UtcNow;
            dbContextBootstrap.ProductosContratados.Add(ProductoContratado.Contratar(
                LineaProductoContratado.Inbound, pagador, TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual,
                vigenteDesdeUtc: ahora.AddDays(-1), ahoraUtc: ahora, declaraSoloInbound: true));
            await dbContextBootstrap.SaveChangesAsync(cancellationToken);
        }

        logger.LogInformation("Línea Inbound de demostración contratada para {Tenant}.", nombreTenantTce);
    }
}

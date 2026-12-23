using CaeManager.Application.Common;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Cumplimiento;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Persistence.Seed;

/// <summary>
/// Datos de la demostración local del agente de la extensión, encima de la rama «Conservas Albatros» de
/// <see cref="GestorCaeCarteraMultiTenantSeeder"/>: un proveedor de plataforma CAE ficticio con el dominio <c>localhost</c>, un
/// Centro que lo usa y una Trabajadora inventada con dos Acreditaciones pendientes, las dos con su PDF. La ve la Gestora CAE
/// de esa rama, cuya Asignación de Cartera cubre el Tenant entero.
///
/// <para>
/// Solo en Development y con <c>DatosPrueba:AgenteExtension</c>. Ninguno de los dos documentos es de salud. Se ejecuta una vez:
/// si la Trabajadora ya existe, no cambia nada.
/// </para>
/// </summary>
public static class AgenteExtensionDemoSeeder
{
    public const string ClaveConfiguracion = "DatosPrueba:AgenteExtension";

    /// <summary>En minúsculas: así lo guarda la entidad, y con otra forma el segundo arranque no lo encontraría.</summary>
    public const string CodigoProveedor = "portal-ficticio";
    public const string NombreProveedor = "Portal CAE ficticio";
    public const string Dominio = "localhost";

    /// <summary>El portal ficticio tiene que ofrecer un Centro con este mismo nombre.</summary>
    public const string NombreCentro = "Centro Demo Norte";

    /// <summary>Y requisitos con estos mismos nombres, que son los de los tipos de documento de TALVEG.</summary>
    public static readonly IReadOnlyList<string> TiposDeDocumento = ["Formación PRL del puesto", "Contrato de Trabajo"];

    private static bool EstaActiva(IConfiguration configuration) =>
        configuration.GetValue<bool>("DatosPrueba:Activo") && configuration.GetValue<bool>(ClaveConfiguracion);

    /// <summary>La guarda, aparte para que el arranque la invoque antes de cualquier escritura. Inerte si la clave no está activa.</summary>
    public static void RechazarFueraDeDevelopment(IConfiguration configuration, IHostEnvironment entorno)
    {
        if (!EstaActiva(configuration))
            return;

        if (!entorno.IsDevelopment())
            throw new InvalidOperationException(
                $"{ClaveConfiguracion} solo puede activarse en Development (entorno actual: {entorno.EnvironmentName}).");
    }

    public static async Task SeedAsync(
        CaeManagerDbContext dbContext, IFileStorageService almacen, IConfiguration configuration, IHostEnvironment entorno,
        ILogger logger, CancellationToken cancellationToken = default)
    {
        if (!EstaActiva(configuration))
            return;

        RechazarFueraDeDevelopment(configuration, entorno);

        var nombres = GestorCaeCarteraMultiTenantSeeder.NombresTenants;
        var tenants = await dbContext.Tenants
            .Where(t => t.Nombre == nombres[0] || t.Nombre == nombres[1])
            .ToDictionaryAsync(t => t.Nombre, t => t.Id, cancellationToken);
        if (!tenants.TryGetValue(nombres[0], out var operadorId) || !tenants.TryGetValue(nombres[1], out var beneficiarioId))
            throw new InvalidOperationException(
                $"{ClaveConfiguracion} se apoya en {GestorCaeCarteraMultiTenantSeeder.ClaveConfiguracion}: activa también esa clave.");

        Guid gestoraId;
        Guid proveedorId;
        using (AmbitoTenantExplicito.Establecer(operadorId))
        {
            gestoraId = await dbContext.Users
                .Where(u => u.Email == GestorCaeCarteraMultiTenantSeeder.EmailGestorCae)
                .Select(u => u.Id).SingleAsync(cancellationToken);
            // El proveedor es de catálogo, pero su registro de auditoría necesita un Tenant: el del Operador CAE externo.
            proveedorId = await SembrarProveedorAsync(dbContext, cancellationToken);
        }

        using (AmbitoTenantExplicito.Establecer(beneficiarioId))
        {
            if (!await dbContext.InstruccionesTratamientoIaTenantPropietario.AnyAsync(cancellationToken))
            {
                dbContext.InstruccionesTratamientoIaTenantPropietario.Add(new InstruccionTratamientoIaTenantPropietario(
                    DatosPruebaSeeder.VersionDpaDemo, DatosPruebaSeeder.VersionAnexoSubencargadosDemo, DateTime.UtcNow,
                    OrigenInstruccionTratamientoIa.AltaManualPlataforma, gestoraId));
                await dbContext.SaveChangesAsync(cancellationToken);
            }

            await SembrarTrabajadoraAsync(dbContext, almacen, proveedorId, nombres[1], cancellationToken);
        }

        logger.LogInformation("Datos de demostración del agente de la extensión listos en «{Tenant}».", nombres[1]);
    }

    private static async Task<Guid> SembrarProveedorAsync(CaeManagerDbContext dbContext, CancellationToken cancellationToken)
    {
        var existente = await dbContext.ProveedoresPlataformaCae
            .Where(p => p.Codigo == CodigoProveedor).Select(p => (Guid?)p.Id).FirstOrDefaultAsync(cancellationToken);
        if (existente is { } id)
            return id;

        var proveedor = new ProveedorPlataformaCae(CodigoProveedor, NombreProveedor);
        dbContext.ProveedoresPlataformaCae.Add(proveedor);
        dbContext.DominiosProveedorPlataformaCae.Add(new DominioProveedorPlataformaCae(proveedor.Id, Dominio));
        await dbContext.SaveChangesAsync(cancellationToken);
        return proveedor.Id;
    }

    private static async Task SembrarTrabajadoraAsync(
        CaeManagerDbContext dbContext, IFileStorageService almacen, Guid proveedorId, string nombreTenant, CancellationToken cancellationToken)
    {
        var dni = DatosPruebaSeeder.GenerarDniValido(62_000_001);
        if (await dbContext.Trabajadores.AnyAsync(t => t.Dni == dni, cancellationToken))
            return;

        // La Empresa propia y su Cliente empresarial son los de la rama: basta un Centro más.
        var modelo = await dbContext.Centros.OrderBy(c => c.CodigoCentro).FirstAsync(cancellationToken);
        var propia = await dbContext.Empresas.FirstAsync(e => e.EsPropia, cancellationToken);
        var hoy = DiaDeNegocio.Hoy();

        var centro = new Centro(
            modelo.ClienteId, propia.Id, nombre: NombreCentro, codigoCentro: "DEMO-AGENTE",
            direccion: "Polígono Demo Norte, nave 7", contacto: null, contratoVigenteHasta: hoy.AddDays(300));
        var canal = CanalGestionDocumental.DePlataforma(
            centro.Id, "Gestión general", proveedorId, "http://localhost:5190/agente/buscar", "demo", "sin-credencial-real");
        canal.MarcarComoPrincipal();

        var trabajadora = Trabajador.DeEmpresa(
            propia.Id, "Lucía", "Prado Ferrer", dni, fechaNacimiento: hoy.AddYears(-32),
            email: "lucia.prado@example.com", telefono: "600000001", puesto: "Operaria de almacén");

        dbContext.Centros.Add(centro);
        dbContext.CanalesGestionDocumental.Add(canal);
        dbContext.Trabajadores.Add(trabajadora);
        dbContext.Asignaciones.Add(new Asignacion(trabajadora.Id, centro.Id, hoy.AddDays(-7)));

        foreach (var nombre in TiposDeDocumento)
        {
            var tipo = await dbContext.TiposDocumento.SingleAsync(t => t.Nombre == nombre, cancellationToken);
            var emision = hoy.AddDays(-10);
            DateOnly? vence = tipo.VigenciaMeses is { } meses ? emision.AddMonths(meses) : null;

            string clave;
            using (var pdf = PilotoOutboundPdf.Generar(
                new PilotoOutboundPdf.Datos(nombre, $"{trabajadora.Nombre} {trabajadora.Apellidos}", nombreTenant, emision, vence), pesado: false))
                clave = await almacen.GuardarAsync(pdf, "documento.pdf", cancellationToken);

            var documento = Documento.DeTrabajador(
                trabajadora.Id, tipo.Id, emision, vence is { } fecha ? VigenciaDocumento.VenceEl(fecha) : VigenciaDocumento.NoCaduca, clave);
            dbContext.Documentos.Add(documento);
            dbContext.AcreditacionesDocumentoPlataforma.Add(new AcreditacionDocumentoPlataforma(documento.Id, canal.Id));
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
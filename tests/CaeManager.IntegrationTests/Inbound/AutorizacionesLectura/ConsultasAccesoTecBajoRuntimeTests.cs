using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.IngresosTec;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public class ConsultasAccesoTecBajoRuntimeTests : EscenarioAccesoInbound
{
    [Fact]
    public async Task Cada_Tenant_TEC_recibe_solo_su_carne_e_ingresos_y_no_genera_un_QR_ajeno()
    {
        var norte = await SembrarAccesoAsync(Tce, Tec, "Norte", "Ana");
        var sur = await SembrarAccesoAsync(OtroTce, OtroTec, "Sur", "Luis");
        var dia = Hoy.AddDays(-1);

        // Los dos Tenants TEC tienen datos propios en el mismo esquema: una fuga en cualquiera de las dos direcciones se ve.
        foreach (var (origen, tce, acceso, zona, nombre) in new[]
                 {
                     (Tec, Tce, norte, "Norte", "Ana"),
                     (OtroTec, OtroTce, sur, "Sur", "Luis")
                 })
        {
            var firmante = new Firmante();
            await using var contexto = Runtime(origen);
            var usuario = origen.UsuarioActual;
            var capacidad = new AutorizacionInbound(usuario);
            var credenciales = new LectorCredencialesTecEnBase(contexto);
            var entradas = new LectorIngresosTecEnBase(contexto);
            var carnes = await new ObtenerCarnesTecQueryHandler(credenciales, firmante, contexto, contexto, usuario, capacidad,
                    new TenantActualAmbiental { TenantId = origen.Id })
                .Handle(new(), CancellationToken.None);
            var ingresos = await new ObtenerIngresosTecQueryHandler(entradas, contexto, usuario, capacidad)
                .Handle(new(dia, dia), CancellationToken.None);

            // El filtro de nombres del handler no debe enmascarar una fuga de las funciones de lectura: una fila cada una.
            (await credenciales.CredencialesAsync()).Should().ContainSingle();
            (await entradas.IngresosAsync(dia, dia)).Should().ContainSingle();

            var carne = carnes.Should().ContainSingle().Which;
            (carne.TenantTceId, carne.CredencialId, carne.TrabajadorId).Should().Be((tce.Id, acceso.Credencial.Id, acceso.Trabajador));
            (carne.ClienteNombre, carne.TrabajadorNombre, carne.EmpresaNombre).Should().Be((tce.Tenant.Nombre, $"{nombre} Vidal", $"Montajes {zona}"));
            carne.Centros.Should().ContainSingle().Which.Nombre.Should().Be($"Nave {zona}");
            carne.Tokens.Should().Equal("QR propio");
            // Contrato sin fecha de fin: el código lleva el máximo, un año contando hoy.
            firmante.Firmadas.Should().ContainSingle().Which.Should().BeEquivalentTo(new CredencialParaFirmar(
                acceso.Credencial.Id, acceso.Credencial.Serie, [new CentroConFechaMaxima(acceso.Contrato.CentroId, Hoy.AddYears(1).AddDays(-1))]));

            var ingreso = ingresos.Should().ContainSingle().Which;
            (ingreso.TenantTceId, ingreso.CentroId, ingreso.TrabajadorId).Should().Be((tce.Id, acceso.Contrato.CentroId, acceso.Trabajador));
            (ingreso.TenantTceNombre, ingreso.CentroNombre, ingreso.TrabajadorNombre).Should().Be((tce.Tenant.Nombre, $"Nave {zona}", $"{nombre} Vidal"));
        }
    }

    private sealed class Firmante : IFirmanteCredencialAcceso
    {
        public List<CredencialParaFirmar> Firmadas { get; } = [];

        public IReadOnlyList<string> Firmar(CredencialParaFirmar credencial)
        {
            Firmadas.Add(credencial);
            return ["QR propio"];
        }

        public CredencialVerificada? Verificar(string? token) => throw new NotSupportedException();
        public IReadOnlyList<ClavePublicaCredencial> ClavesPublicasVigentes() => throw new NotSupportedException();
    }
}

// Cada prueba tiene su propia base. Solo la preparación usa la conexión propietaria.
public abstract class EscenarioAccesoInbound : IAsyncLifetime
{
    protected sealed record Sesion(Tenant Tenant, string Rol)
    {
        public Guid Id => Tenant.Id;
        public Guid Usuario { get; } = Guid.NewGuid();
        public CurrentUserServiceFalso UsuarioActual => new(Usuario, Rol, tenantOrigenId: Id, papel: PapelActivo.TenantDeOrigen);
    }

    protected sealed record Acceso(ContratoAcceso Contrato, Guid Trabajador, Guid Tipo, CredencialAcceso Credencial);

    protected readonly string Cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    protected readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    protected readonly Sesion Tce = new(new Tenant("Tenant TCE Norte"), Roles.GestorCae);
    protected readonly Sesion OtroTce = new(new Tenant("Tenant TCE Sur"), Roles.GestorCae);
    protected readonly Sesion Tec = new(new Tenant("Tenant TEC Norte"), Roles.Administrador);
    protected readonly Sesion OtroTec = new(new Tenant("Tenant TEC Sur"), Roles.Administrador);

    public async Task InitializeAsync()
    {
        await using var db = Contexto(Tce.Id);
        await db.Database.MigrateAsync();
        var roles = await db.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
        foreach (var sesion in new[] { Tce, OtroTce, Tec, OtroTec })
        {
            db.Tenants.Add(sesion.Tenant);
            var correo = $"{sesion.Usuario:N}@caemanager.local";
            db.Users.Add(new ApplicationUser
            {
                Id = sesion.Usuario,
                TenantId = sesion.Id,
                NombreCompleto = "Usuario de prueba",
                UserName = correo,
                NormalizedUserName = correo.ToUpperInvariant(),
                Email = correo,
                NormalizedEmail = correo.ToUpperInvariant(),
                EmailConfirmed = true,
                SecurityStamp = Guid.NewGuid().ToString(),
                ConcurrencyStamp = Guid.NewGuid().ToString()
            });
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = sesion.Usuario, RoleId = roles[sesion.Rol] });
        }
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(Cadena);

    protected async Task<Acceso> SembrarAccesoAsync(Sesion tce, Sesion tec, string zona, string nombre)
    {
        var ahora = DateTime.UtcNow;
        var inicio = DiaDeNegocio.InicioEnUtc(Hoy.AddDays(-1)).AddHours(8);
        await using var destino = Contexto(tce.Id);
        var clienteEmpresarial = Empresa.CrearComoCliente($"Cliente empresarial {zona}", "B10380186", false, null, null);
        var empresa = new Empresa($"Montajes {zona}", "B10380194");
        var centro = new Centro(clienteEmpresarial.Id, clienteEmpresarial.Id, $"Nave {zona}");
        var tipo = new TipoDocumento("Formación PRL", null, false, 0, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        destino.Empresas.AddRange(clienteEmpresarial, empresa);
        destino.Centros.Add(centro);
        destino.TiposDocumento.Add(tipo);
        destino.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound,
            $"cus_Pagador{zona}", TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, ahora.AddDays(-30), ahora));
        await destino.SaveChangesAsync();
        var contrato = ContratoAcceso.Crear(clienteEmpresarial.Id, centro.Id, empresa.Id, Hoy.AddDays(-10), null, null);
        contrato.VincularTenantContratista(tec.Id);
        destino.ContratosAcceso.Add(contrato);
        await destino.SaveChangesAsync();

        await using var origen = Contexto(tec.Id);
        var propia = new Empresa(empresa.RazonSocial, "B10380194");
        origen.Empresas.Add(propia);
        await origen.SaveChangesAsync();
        var trabajador = Trabajador.DeEmpresa(propia.Id, nombre, "Vidal", "12345678Z");
        origen.Trabajadores.Add(trabajador);
        await origen.SaveChangesAsync();
        origen.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            tce.Id, contrato.Id, centro.Id, trabajador.Id, tec.Usuario, inicio.AddDays(-1)));
        await origen.SaveChangesAsync();
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(Cadena, tec.Id);

        var instantanea = $"{nombre} {zona}";
        destino.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), tipo.Id,
            new EvidenciaInbound.Sujeto(trabajador.Id, instantanea, "12345678Z"), Hoy.AddDays(-5), Hoy.AddDays(30), false, null,
            new EvidenciaInbound.ArchivoCopiado($"{tce.Id:N}/evidencias/{Guid.NewGuid():N}.pdf", new string('a', 64)),
            tce.Usuario, inicio.AddHours(-2)));
        var credencial = CredencialAcceso.Emitir(new CredencialAcceso.Sujeto(tec.Id, trabajador.Id, instantanea, "12345678Z"),
            tce.Usuario, inicio.AddHours(-1), serieAnterior: null);
        destino.CredencialesAcceso.Add(credencial);
        await destino.SaveChangesAsync();
        var sujeto = new RegistroAcceso.Sujeto(credencial.Id, tec.Id, trabajador.Id, instantanea);
        var entrada = RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
            new RegistroAcceso.LugarRegistroAcceso(centro.Id, contrato.Id, empresa.Id), sujeto,
            VeredictoRegistroAcceso.Autorizado, inicio, ahora, tce.Usuario, null, Guid.NewGuid());
        destino.RegistrosAcceso.Add(entrada);
        await destino.SaveChangesAsync();
        destino.RegistrosAcceso.Add(RegistroAcceso.RegistrarSalida(entrada, MedioRegistroAcceso.PorteriaWeb, sujeto,
            VeredictoRegistroAcceso.Autorizado, inicio.AddHours(3), ahora, tce.Usuario, null, Guid.NewGuid()));
        await destino.SaveChangesAsync();
        return new(contrato, trabajador.Id, tipo.Id, credencial);
    }

    protected CaeManagerDbContext Runtime(Sesion sesion) => Contexto(sesion.Id, sesion.UsuarioActual);

    private CaeManagerDbContext Contexto(Guid tenantId, ICurrentUserService? usuario = null)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuario is null ? Cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(Cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuario is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls), new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    protected sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}

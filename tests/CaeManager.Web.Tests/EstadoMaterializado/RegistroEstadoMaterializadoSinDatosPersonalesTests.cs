using System.Data.Common;
using CaeManager.Application.EstadoMaterializado.Frescura;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.EstadoMaterializado;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Tests.EstadoMaterializado;

public class RegistroEstadoMaterializadoSinDatosPersonalesTests
{
    private const string DireccionPersonal = "persona@ejemplo.test";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tras_confirmar_se_avisa_solo_al_usuario_del_tenant_de_la_transaccion_y_se_sanea_el_fallo(
        bool fallaComprobacion)
    {
        var tenantPropietarioId = Guid.NewGuid();
        var tenantAjenoId = Guid.NewGuid();
        var registro = new RegistroQueCapturaTodo<AvisoEstadoTrasConfirmarInterceptor>();
        var notificador = new NotificadorQueFallaTrasPublicar();
        var interceptor = new AvisoEstadoTrasConfirmarInterceptor(notificador, registro);
        var avisoPropio = new AvisoCambioEstado(tenantPropietarioId, 17, [Guid.NewGuid()]);
        var avisoAjeno = new AvisoCambioEstado(tenantAjenoId, 19, [Guid.NewGuid()]);
        var avisosDelUsuarioAutorizado = new List<AvisoCambioEstado>();
        var avisosDelUsuarioDeOtroTenant = new List<AvisoCambioEstado>();
        using var circuitoAutorizado = notificador.Suscribir(tenantPropietarioId, avisosDelUsuarioAutorizado.Add);
        using var circuitoFueraDelTenant = notificador.Suscribir(tenantAjenoId, avisosDelUsuarioDeOtroTenant.Add);
        await using var conexion = new SqliteConnection("Data Source=:memory:");
        conexion.CreateFunction<string, bool, string>("current_setting", (_, _) => fallaComprobacion
            ? throw new IOException($"No se pudo comprobar el Tenant propietario de {DireccionPersonal}.")
            : tenantPropietarioId.ToString());
        var opciones = new DbContextOptionsBuilder().UseSqlite(conexion).AddInterceptors(interceptor).Options;
        await using var contexto = new DbContext(opciones);
        await using var transaccion = await contexto.Database.BeginTransactionAsync();
        interceptor.Anotar(contexto, avisoPropio);
        interceptor.Anotar(contexto, avisoAjeno);
        avisosDelUsuarioAutorizado.Should().BeEmpty();
        interceptor.PendientesDe(contexto).Should().Be(2);

        await transaccion.CommitAsync();

        avisosDelUsuarioDeOtroTenant.Should().BeEmpty();
        registro.DebeEstarLimpioDeDatosPersonales(DireccionPersonal, tenantAjenoId.ToString());
        var aviso = registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which;
        if (fallaComprobacion)
        {
            avisosDelUsuarioAutorizado.Should().BeEmpty();
            aviso.Contenido.Should().Contain(
                    "Estado materializado: no se pudo comprobar el Tenant propietario de la transacción antes del COMMIT; no se avisa.")
                .And.Contain("CodigoError=EstadoMaterializado.ComprobacionTenantFallida")
                .And.Contain("Diagnostico=SqliteException");
        }
        else
        {
            avisosDelUsuarioAutorizado.Should().Equal(avisoPropio);
            aviso.Contenido.Should().Contain(
                    $"Estado materializado: no se pudo avisar a los circuitos del Tenant propietario {tenantPropietarioId} (versión 17).")
                .And.Contain($"TenantId={tenantPropietarioId}").And.Contain("Diagnostico=IOException");
        }
    }

    [Fact]
    public async Task Si_fallan_el_recalculo_tras_el_guardado_y_su_encolado_se_registran_los_ids_los_disparadores_y_el_diagnostico()
    {
        var tenantId = Guid.NewGuid();
        var cambios = new CambiosEstadoDetectados();
        cambios.De(tenantId).Disparadores.UnionWith([nameof(Documento), nameof(Trabajador)]);
        var registro = new RegistroQueCapturaTodo<RecalculoEstadoEnLinea>();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=sin-servidor;Username=x;Password=x")
            .AddInterceptors(new ConexionQueFalla())
            .Options;
        await using var contexto = new CaeManagerDbContext(
            opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = tenantId });
        var recalculo = new RecalculoEstadoEnLinea(contexto, null!, registro);

        await recalculo.ProcesarFueraDeTransaccionAsync(cambios);

        registro.DebeEstarLimpioDeDatosPersonales(DireccionPersonal);
        var errores = registro.Entradas.Where(e => e.Nivel == LogLevel.Error).ToList();
        errores.Should().HaveCount(2);
        errores[0].Contenido.Should().Contain("Estado materializado: falló el recálculo tras el guardado; se encola el recálculo");
        errores[1].Contenido.Should().Contain("Estado materializado: tampoco se pudo encolar el recálculo");
        errores.Should().OnlyContain(e => e.Contenido.Contains($"TenantIds={tenantId}")
            && e.Contenido.Contains($"Disparadores={tenantId}: {nameof(Documento)}, {nameof(Trabajador)}")
            && e.Contenido.Contains("Diagnostico=IOException"));
    }

    private sealed class ConexionQueFalla : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            throw new IOException($"No se pudo abrir la conexión de {DireccionPersonal}.");
    }

    private sealed class NotificadorQueFallaTrasPublicar : INotificadorEstadoTenant
    {
        private readonly NotificadorEstadoTenant _notificador = new();

        public IDisposable Suscribir(Guid tenantId, Action<AvisoCambioEstado> alRecibir) =>
            _notificador.Suscribir(tenantId, alRecibir);

        public void Publicar(AvisoCambioEstado aviso)
        {
            _notificador.Publicar(aviso);
            throw new IOException($"Falló la publicación del aviso de {DireccionPersonal}.");
        }

        public int SuscripcionesDe(Guid tenantId) => _notificador.SuscripcionesDe(tenantId);
    }
}

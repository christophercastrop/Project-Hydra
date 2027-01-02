using System.Data;
using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Inbound.Senales;
using CaeManager.Application.TiposDocumento.Commands.CrearTipoDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.HerramientasPdf;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using PdfSharp.Pdf;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class SubidaDocumentalTecBajoRuntimeTests : EscenarioAccesoInbound
{
    private readonly AlmacenDeSiembraInboundEnMemoria _almacen = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task X2_el_Tenant_TCE_del_contrato_y_las_asignaciones_comparten_una_instantanea(bool conBloqueoDeSubida)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var observador = new ObservadorDeInstantanea();
        await using var proveedor = Aplicacion(Tec, servicios =>
            servicios.ConfigureDbContext<CaeManagerDbContext>(opciones => opciones.AddInterceptors(observador)));
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var ambito = proveedor.CreateAsyncScope();
        var emisor = ambito.ServiceProvider.GetRequiredService<ISender>();

        async Task<Result> LeerAsync(CancellationToken ct)
        {
            var filas = await emisor.Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false), ct);
            filas.Should().ContainSingle().Which.SujetoId.Should().Be(fila.SujetoId);
            return Result.Exito();
        }

        if (conBloqueoDeSubida)
        {
            var bloqueo = ambito.ServiceProvider.GetRequiredService<IBloqueoAsignacionTrabajadorContrato>();
            var escritura = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var resultado = await bloqueo.EjecutarConAsignacionBloqueadaAsync(fila.ContratoAccesoId, fila.SujetoId, async ct =>
            {
                var transaccion = escritura.Database.CurrentTransaction!;
                transaccion.GetDbTransaction().IsolationLevel.Should().Be(IsolationLevel.ReadCommitted);
                var lectura = await LeerAsync(ct);
                escritura.Database.CurrentTransaction.Should().BeSameAs(transaccion);
                observador.Lecturas.Should().OnlyContain(l => l.Transaccion != transaccion.TransactionId);
                return lectura;
            });
            resultado.EsExitoso.Should().BeTrue();
        }
        else
            await LeerAsync(CancellationToken.None);

        observador.Lecturas.Select(l => l.Origen).Should().BeEquivalentTo(
            ["app_inbound_tec_requerimientos", "app_inbound_tec_contratos_vinculados", "AsignacionesTrabajadorContratoAcceso"]);
        observador.Lecturas.Select(l => l.Transaccion).Distinct().Should().ContainSingle();
        observador.Lecturas.Should().OnlyContain(l => l.Aislamiento == IsolationLevel.RepeatableRead);
    }

    private sealed class ObservadorDeInstantanea : DbCommandInterceptor
    {
        public List<(string Origen, Guid Transaccion, IsolationLevel Aislamiento)> Lecturas { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            foreach (var origen in new[] { "app_inbound_tec_requerimientos", "app_inbound_tec_contratos_vinculados", "AsignacionesTrabajadorContratoAcceso" })
            {
                if (!command.CommandText.Contains(origen, StringComparison.Ordinal))
                    continue;

                var transaccion = eventData.Context?.Database.CurrentTransaction
                    ?? throw new InvalidOperationException($"Lectura de {origen} fuera de la instantánea.");
                Lecturas.Add((origen, transaccion.TransactionId, transaccion.GetDbTransaction().IsolationLevel));
            }
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_alta_no_escribe_si_el_Centro_causa_baja_mientras_espera_al_original(bool deEmpresa)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana", deEmpresa: deEmpresa);
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var proveedor = Aplicacion(Tec);
        await using var ambito = proveedor.CreateAsyncScope();
        await using var tec = Runtime(Tec);
        var tipo = await tec.TiposDocumento.Where(t => t.Nombre == fila.TipoDocumentoNombre).Select(t => t.Id).SingleAsync();
        var centro = await tec.AsignacionesTrabajadorContratoAcceso.Select(a => a.CentroId).SingleAsync();
        await using var retenedor = Runtime(Tec);
        var bloqueo = new BloqueoAsignacionTrabajadorContratoEnBase(retenedor);
        Task<RespuestaSubidaTec>? subida = null;
        var retenido = await bloqueo.EjecutarConLecturaReservadaAsync(async ct =>
        {
            await bloqueo.SerializarOriginalAsync(fila.SujetoId, tipo, ct);
            subida = SubirAsync(ambito.ServiceProvider, fila.Id);
            await EsperarUnaSesionBloqueadaAsync("el alta ya leyó el requerimiento", soloConsultivo: true);
            await using var tce = Runtime(Tce);
            (await tce.Centros.Where(c => c.Id == centro).ExecuteUpdateAsync(c => c
                .SetProperty(x => x.EstaEliminado, true).SetProperty(x => x.EliminadoEnUtc, DateTime.UtcNow), ct))
                .Should().Be(1);
            return Result.Exito();
        });
        retenido.EsExitoso.Should().BeTrue();
        var respuesta = await subida!.WaitAsync(TimeSpan.FromSeconds(60));
        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado.Mensaje);
        (await tec.Documentos.AnyAsync()).Should().BeFalse();
        (await tec.EventosBandejaSalida.AnyAsync(e => e.Tipo == DocumentoSubidoPorTec.TipoEstable)).Should().BeFalse();
        _almacen.Archivos.Should().BeEmpty();
    }

    /// <summary>Con el Centro de baja, el Tenant TEC consulta lo entregado, pero no sube, no asigna ni acepta. Rechazar sí se puede.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_el_Centro_de_baja_se_consulta_lo_entregado_y_no_se_pide_ni_se_admite_nada_mas(bool conDocumento)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        await using var proveedor = Aplicacion(Tec);
        if (conDocumento)
        {
            using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
            await using var alta = proveedor.CreateAsyncScope();
            (await SubirAsync(alta.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        }

        await using var tec = Runtime(Tec);
        var contratos = new LectorContratosVinculadosTecEnBase(tec);
        (await contratos.ContratoAdmiteAsignacionesAsync(fila.ContratoAccesoId)).Should().BeTrue("control: el Centro está vigente");
        (await contratos.ContratosVinculadosAsync()).Should().ContainSingle().Which.CentroEliminado.Should().BeFalse();
        var asignacion = await tec.AsignacionesTrabajadorContratoAcceso.AsNoTracking().SingleAsync();
        await using (var tce = Runtime(Tce))
            (await tce.Centros.Where(c => c.Id == asignacion.CentroId)
                .ExecuteUpdateAsync(c => c.SetProperty(x => x.EstaEliminado, true).SetProperty(x => x.EliminadoEnUtc, DateTime.UtcNow))).Should().Be(1);

        (await contratos.ContratoAdmiteAsignacionesAsync(fila.ContratoAccesoId)).Should().BeFalse();
        (await contratos.ContratosVinculadosAsync()).Should().ContainSingle().Which.CentroEliminado.Should().BeTrue();

        using var tenantTec = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using (var ambito = proveedor.CreateAsyncScope())
        {
            var emisor = ambito.ServiceProvider.GetRequiredService<ISender>();
            var filas = await emisor.Send(new ObtenerRequerimientosTecQuery());
            filas.Should().HaveCount(conDocumento ? 1 : 0);
            filas.Where(f => !f.CentroEliminado || f.AdmiteSubida).Should().BeEmpty();
            (await emisor.Send(new ObtenerHistorialDocumentalTecQuery(fila.ContratoAccesoId, fila.Id))).Should().HaveCount(conDocumento ? 1 : 0);
            var intento = await emisor.Send(new SubirDocumentoRequerimientoTecCommand(
                fila.ContratoAccesoId, fila.TipoDocumentoId, fila.Sujeto, fila.SujetoId,
                Hoy, Hoy.AddYears(1), $"{Tec.Id:N}/centro-de-baja.pdf", null)
            { EsperabaAlta = !conDocumento });
            intento.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado);
        }

        await using (var tce = Runtime(Tce))
            (await tce.ContratosAcceso.Where(c => c.Id == fila.ContratoAccesoId)
                .ExecuteUpdateAsync(c => c.SetProperty(x => x.Estado, EstadoContratoAcceso.PendienteDeConfirmar))).Should().Be(1);
        var decisor = new DecisorContratoAccesoTecEnBase(tec);
        (await decisor.DecidirAsync(fila.ContratoAccesoId, aceptar: true)).Should().Be(ResultadoDecisionContratoTec.NadaQueDecidir);
        (await decisor.DecidirAsync(fila.ContratoAccesoId, aceptar: false)).Should().Be(ResultadoDecisionContratoTec.Rechazado);
        (await tec.Documentos.CountAsync()).Should().Be(conDocumento ? 1 : 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_asignacion_rechazada_no_da_requerimientos_ni_permite_alta_o_renovacion(bool conDocumento)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        await using var proveedor = Aplicacion(Tec);
        if (conDocumento)
        {
            using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
            await using var alta = proveedor.CreateAsyncScope();
            (await SubirAsync(alta.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        }

        await using var tec = Runtime(Tec);
        var asignacion = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync();
        await using (var tce = Runtime(Tce))
        {
            var decision = await new DecisorAsignacionTrabajadorTceEnBase(tce)
                .DecidirAsync(fila.ContratoAccesoId, asignacion.Id, confirmar: false);
            decision.Should().Be(RespuestaDecisionAsignacion.RechazadaTrasConfirmar);
        }

        using var tenantTec = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var ambito = proveedor.CreateAsyncScope();
        var emisor = ambito.ServiceProvider.GetRequiredService<ISender>();
        (await emisor.Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false))).Should().BeEmpty();
        (await emisor.Send(new ObtenerHistorialDocumentalTecQuery(fila.ContratoAccesoId, fila.Id))).Should().BeEmpty();
        var llamadas = _almacen.Llamadas;
        var intento = await emisor.Send(new SubirDocumentoRequerimientoTecCommand(
            fila.ContratoAccesoId, fila.TipoDocumentoId, fila.Sujeto, fila.SujetoId,
            Hoy, Hoy.AddYears(2), $"{Tec.Id:N}/intento.pdf", null));
        intento.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado);
        (await SubirAsync(ambito.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Error);
        _almacen.Llamadas.Should().Be(llamadas);
        (await tec.Documentos.CountAsync()).Should().Be(conDocumento ? 1 : 0);
    }

    [Fact]
    public async Task Un_contrato_de_otro_Tenant_TEC_no_admite_subida_ni_renovacion()
    {
        var propio = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var ajeno = await PrepararAsync(OtroTce, OtroTec, "Sur", "Luis");
        await using var proveedor = Aplicacion(Tec);

        await RechazarAsync();
        await ComprobarAsync(null);

        using (AmbitoTenantExplicito.Establecer(Tec.Id))
        await using (var ambito = proveedor.CreateAsyncScope())
        {
            var resultado = await SubirAsync(ambito.ServiceProvider, propio.Id);
            resultado.Resultado.Should().Be(ResultadoSubidaTec.Subido, resultado.Mensaje);
        }
        var archivo = _almacen.Archivos.Keys.Should().ContainSingle().Which;
        archivo.Should().StartWith($"{Tec.Id:N}/");
        await using var lectura = Runtime(Tec);
        var vigente = await lectura.Documentos.AsNoTracking().SingleAsync();
        vigente.TrabajadorId.Should().Be(propio.SujetoId);
        vigente.ArchivoUrl.Should().Be(archivo);
        vigente.FechaVencimiento.Should().Be(Hoy.AddYears(1));

        // Ya existe un Documento vigente del mismo sujeto y tipo propio. Una subida aceptada lo renovaría.
        await RechazarAsync();
        await ComprobarAsync(vigente);

        async Task RechazarAsync()
        {
            using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
            await using var ambito = proveedor.CreateAsyncScope();
            var servicios = ambito.ServiceProvider;
            var llamadas = _almacen.Llamadas;
            var respuesta = await SubirAsync(servicios, ajeno.Id);
            respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
            respuesta.Mensaje.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado.Mensaje);

            // Saltar la pantalla y cambiar solo el contrato, o enviar la clave ajena completa.
            foreach (var fila in new[] { propio, ajeno })
            {
                var intento = await servicios.GetRequiredService<ISender>().Send(new SubirDocumentoRequerimientoTecCommand(
                    ajeno.ContratoAccesoId, fila.TipoDocumentoId, fila.Sujeto, fila.SujetoId,
                    Hoy, Hoy.AddYears(2), $"{Tec.Id:N}/intento.pdf", null));
                intento.EsFallido.Should().BeTrue();
                intento.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado.Codigo);
            }
            _almacen.Llamadas.Should().Be(llamadas, "el rechazo precede incluso a la apertura del archivo");
        }

        async Task ComprobarAsync(Documento? anterior)
        {
            await using var tec = Runtime(Tec);
            await using var otroTec = Runtime(OtroTec);
            await using var tce = Runtime(Tce);
            await using var otroTce = Runtime(OtroTce);
            (await otroTec.Documentos.AnyAsync()).Should().BeFalse();
            (await otroTce.SenalesInbound.AnyAsync()).Should().BeFalse();
            var documentos = await tec.Documentos.ToListAsync();
            var senales = await tce.SenalesInbound.ToListAsync();
            if (anterior is null)
            {
                documentos.Should().BeEmpty();
                senales.Should().BeEmpty();
                _almacen.Archivos.Should().BeEmpty();
                return;
            }

            var actual = documentos.Should().ContainSingle().Which;
            (actual.Id, actual.Version, actual.ArchivoUrl).Should().Be((anterior.Id, anterior.Version, anterior.ArchivoUrl));
            actual.SustituidoPorDocumentoId.Should().BeNull();
            _almacen.Archivos.Keys.Should().Equal(anterior.ArchivoUrl!);
            var senal = senales.Should().ContainSingle().Which;
            (senal.ContratoAccesoId, senal.TenantOrigenId, senal.ObjetoId).Should().Be((propio.ContratoAccesoId, Tec.Id, anterior.Id));
        }
    }

    [Fact]
    public async Task Corregir_relee_el_veredicto_despues_de_esperar_al_original()
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        var lector = new VeredictoDelOriginal();
        await using var proveedor = Aplicacion(Tec, servicios => servicios.AddSingleton<ILectorVeredictosTec>(lector));
        await using (var alta = proveedor.CreateAsyncScope())
            (await SubirAsync(alta.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        await using var pestana = proveedor.CreateAsyncScope();
        var emisor = pestana.ServiceProvider.GetRequiredService<ISender>();
        var visto = (await emisor.Send(new ObtenerRequerimientosTecQuery())).Single().PendienteDeValidacion!;
        await using var primero = Runtime(Tec);
        await using var tx = await primero.Database.BeginTransactionAsync();
        await primero.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT "Id" FROM "Documentos" WHERE "Id" = {visto.DocumentoId} FOR UPDATE""");
        using var pdf = new MemoryStream(_almacen.Archivos.Values.Single());
        var clave = await _almacen.GuardarAsync(pdf, "correccion.pdf");
        var intento = emisor.Send(new SubirDocumentoRequerimientoTecCommand(
            fila.ContratoAccesoId, fila.TipoDocumentoId, fila.Sujeto, fila.SujetoId,
            Hoy, Hoy.AddYears(1), clave, null)
        { Corregir = visto });
        await EsperarUnaSesionBloqueadaAsync("la sustitución espera al bloqueo del original");
        lector.Fila = new(fila.ContratoAccesoId, visto.DocumentoId, fila.TipoDocumentoId, EstadoVeredictoTec.Rechazada,
            null, null, DateTime.UtcNow, Hoy, Hoy.AddYears(1), false);
        await tx.CommitAsync();
        (await intento).Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        (await primero.Documentos.AsNoTracking().SingleAsync()).Id.Should().Be(visto.DocumentoId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_subida_real_de_una_pestana_anterior_no_sustituye_la_correccion(bool conOriginal)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var proveedor = Aplicacion(Tec);
        if (conOriginal)
        {
            await using var alta = proveedor.CreateAsyncScope();
            (await SubirAsync(alta.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        }
        await using var primera = proveedor.CreateAsyncScope();
        await using var segunda = proveedor.CreateAsyncScope();
        async Task<Guid> Abrir(IServiceProvider sp) =>
            (await sp.GetRequiredService<ISender>().Send(new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true))).Single().Id;
        var antigua = await Abrir(primera.ServiceProvider);
        var actual = await Abrir(segunda.ServiceProvider);
        (await SubirAsync(segunda.ServiceProvider, actual)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        (await SubirAsync(primera.ServiceProvider, antigua)).Resultado.Should().Be(ResultadoSubidaTec.Error);
        (await SubirAsync(primera.ServiceProvider, antigua)).Resultado.Should().Be(ResultadoSubidaTec.Error);
        var refrescada = await Abrir(primera.ServiceProvider);
        (await SubirAsync(primera.ServiceProvider, refrescada)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        await using var lectura = Runtime(Tec);
        (await lectura.Documentos.CountAsync()).Should().Be(conOriginal ? 3 : 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_pestana_anterior_no_sustituye_la_renovacion_de_un_original_aceptado(bool vencidoEnTce)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        var lector = new VeredictoDelOriginal();
        await using var proveedor = Aplicacion(Tec, servicios => servicios.AddSingleton<ILectorVeredictosTec>(lector));
        await using (var alta = proveedor.CreateAsyncScope())
            (await SubirAsync(alta.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);

        await using var lectura = Runtime(Tec);
        var original = await lectura.Documentos.AsNoTracking().SingleAsync();
        // La URL directa también admite abrir la subida con la aceptación todavía vigente.
        lector.Fila = new(fila.ContratoAccesoId, original.Id, fila.TipoDocumentoId, EstadoVeredictoTec.Aceptada,
            null, null, DateTime.UtcNow.AddDays(-2), Hoy.AddMonths(-2), vencidoEnTce ? Hoy.AddDays(-1) : Hoy.AddMonths(6), false);
        await using var antigua = proveedor.CreateAsyncScope();
        await using var actual = proveedor.CreateAsyncScope();
        foreach (var servicios in new[] { antigua.ServiceProvider, actual.ServiceProvider })
        {
            var vista = (await servicios.GetRequiredService<ISender>().Send(new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true))).Single();
            vista.DocumentosVigentes.Should().Be(1);
            vista.EstadoDocumento.Should().Be(vencidoEnTce ? EstadoDocumento.Vencido : EstadoDocumento.Vigente);
            vista.Veredicto!.Estado.Should().Be(EstadoVeredictoTec.Aceptada);
        }

        (await SubirAsync(actual.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        var nuevo = await lectura.Documentos.AsNoTracking().SingleAsync(d => d.SustituidoEnUtc == null);
        nuevo.Id.Should().NotBe(original.Id);
        var trasSubir = (await actual.ServiceProvider.GetRequiredService<ISender>().Send(new ObtenerRequerimientosTecQuery())).Single();
        trasSubir.Veredicto!.DocumentoOrigenId.Should().Be(original.Id);
        trasSubir.EstadoDocumento.Should().Be(vencidoEnTce ? EstadoDocumento.Vencido : EstadoDocumento.Vigente);
        trasSubir.PendienteDeValidacion!.DocumentoId.Should().Be(nuevo.Id);
        var intento = await SubirAsync(antigua.ServiceProvider, fila.Id);
        intento.Mensaje.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado.Mensaje);
        (await lectura.Documentos.CountAsync()).Should().Be(2);
        (await lectura.Documentos.AsNoTracking().SingleAsync(d => d.SustituidoEnUtc == null)).Id.Should().Be(nuevo.Id);
    }

    [Theory]
    [InlineData(2, EstadoRevisionNivelTec.Incompleta, TareaDocumentalTec.Completar)]
    [InlineData(2, EstadoRevisionNivelTec.Rechazada, TareaDocumentalTec.Corregir)]
    [InlineData(1, EstadoRevisionNivelTec.Incompleta, TareaDocumentalTec.Completar)]
    [InlineData(1, EstadoRevisionNivelTec.Rechazada, TareaDocumentalTec.Corregir)]
    [InlineData(0, EstadoRevisionNivelTec.Rechazada, TareaDocumentalTec.Corregir)]
    public async Task El_plan_conserva_la_subsanacion_de_pago_con_vigencias_historicas_distintas(
        int vigentes, EstadoRevisionNivelTec estado, TareaDocumentalTec esperada)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        Guid pago;
        await using (var destino = Runtime(Tce))
        {
            var contrato = await destino.ContratosAcceso.SingleAsync(c => c.Id == fila.ContratoAccesoId);
            var tipo = await destino.TiposDocumento.SingleAsync(t => t.Id == fila.TipoDocumentoId);
            var plantilla = PlantillaRequisitos.ParaExigenciasDe(contrato.ClienteEmpresarialId);
            pago = plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(
                OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.Fija, 12, null, false, null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec)).Id;
            destino.PlantillasRequisitos.Add(plantilla);
            await destino.SaveChangesAsync();
        }

        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var origen = Runtime(Tec);
        var tipoTec = await origen.TiposDocumento.SingleAsync(t => t.Nombre == fila.TipoDocumentoNombre);
        var original = Documento.DeTrabajador(fila.SujetoId, tipoTec.Id, Hoy.AddMonths(-2),
            VigenciaDocumento.VenceEl(Hoy.AddMonths(6)), $"{Tec.Id:N}/original.pdf");
        origen.Documentos.Add(original);
        await origen.SaveChangesAsync();
        var lector = new VeredictoDelOriginal
        {
            Fila = new(fila.ContratoAccesoId, original.Id, fila.TipoDocumentoId, EstadoVeredictoTec.Aceptada,
                null, null, DateTime.UtcNow.AddDays(-2), original.FechaEmision, original.FechaVencimiento, false)
            {
                Revisiones = [new(pago, estado, DateTime.UtcNow.AddDays(-1), false)]
            }
        };
        original.CorregirVigencia(original.FechaEmision, VigenciaDocumento.VenceEl(Hoy.AddDays(-1)));
        for (var i = 0; i < vigentes; i++)
            origen.Documentos.Add(Documento.DeTrabajador(fila.SujetoId, tipoTec.Id, Hoy, VigenciaDocumento.NoCaduca, $"{Tec.Id:N}/{i}.pdf"));
        await origen.SaveChangesAsync();

        await using var proveedor = Aplicacion(Tec, servicios => servicios.AddSingleton<ILectorVeredictosTec>(lector));
        await using var ambito = proveedor.CreateAsyncScope();
        var emisor = ambito.ServiceProvider.GetRequiredService<ISender>();
        var plan = await emisor.Send(new ObtenerPlanDocumentalTecQuery(fila.ContratoAccesoId));
        var tarea = plan!.Sujetos.Single().Requerimientos.Single();
        tarea.Tarea.Should().Be(esperada);
        (tarea.OriginalParaCorreccion is not null).Should().Be(vigentes == 1);
        tarea.AdmiteSubida.Should().Be(vigentes <= 1);
        tarea.MotivoBloqueoSubida.Should().Be(vigentes > 1 ? MotivoBloqueoSubidaTec.VariosOriginalesVigentes : null);
        if (vigentes == 1)
        {
            using var pdf = new PdfDocument();
            pdf.AddPage();
            using var contenido = new MemoryStream();
            pdf.Save(contenido, false);
            contenido.Position = 0;
            var clave = await _almacen.GuardarAsync(contenido, "correccion.pdf");
            var resultado = await emisor.Send(new SubirDocumentoRequerimientoTecCommand(
                fila.ContratoAccesoId, fila.TipoDocumentoId, fila.Sujeto, fila.SujetoId,
                Hoy, Hoy.AddYears(1), clave, null)
            { Corregir = tarea.OriginalParaCorreccion });
            resultado.EsExitoso.Should().BeTrue();
        }
        else if (vigentes == 0)
            (await SubirAsync(ambito.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        if (vigentes <= 1)
        {
            var despues = await emisor.Send(new ObtenerPlanDocumentalTecQuery(fila.ContratoAccesoId));
            var actual = despues!.Sujetos.Single().Requerimientos.Single();
            actual.Tarea.Should().Be(esperada);
            actual.AdmiteSubida.Should().BeTrue();
            actual.OriginalParaCorreccion!.DocumentoId.Should().NotBe(original.Id);
            actual.OriginalParaCorreccion.DocumentoId.Should().NotBe(tarea.OriginalParaCorreccion?.DocumentoId ?? Guid.Empty);
        }
    }

    [Fact]
    public async Task Una_pestana_con_dos_originales_no_renueva_el_que_queda_tras_la_espera()
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var proveedor = Aplicacion(Tec);
        await using (var alta = proveedor.CreateAsyncScope())
            (await SubirAsync(alta.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        await using var otra = Runtime(Tec);
        var anterior = await otra.Documentos.SingleAsync();
        using var pdf = new MemoryStream(_almacen.Archivos.Values.Single());
        var clave = await _almacen.GuardarAsync(pdf, "segundo.pdf");
        var segundo = Documento.DeTrabajador(fila.SujetoId, anterior.TipoDocumentoId, Hoy, VigenciaDocumento.NoCaduca, clave);
        otra.Documentos.Add(segundo);
        await otra.SaveChangesAsync();

        await using var pestana = proveedor.CreateAsyncScope();
        var emisor = pestana.ServiceProvider.GetRequiredService<ISender>();
        var abrir = new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true);
        var vista = (await emisor.Send(abrir)).Single();
        vista.DocumentosVigentes.Should().Be(2);
        vista.AdmiteSubida.Should().BeFalse();
        var historial = await emisor.Send(new ObtenerHistorialDocumentalTecQuery(fila.ContratoAccesoId, fila.Id));
        historial.Select(v => v.DocumentoId).Should().BeEquivalentTo([anterior.Id, segundo.Id]);
        await using var tx = await otra.Database.BeginTransactionAsync();
        var asignacion = (await otra.AsignacionesTrabajadorContratoAcceso.SingleAsync()).Id;
        await otra.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT "Id" FROM "AsignacionesTrabajadorContratoAcceso" WHERE "Id" = {asignacion} FOR UPDATE""");
        anterior.SustituirPor(segundo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        await otra.SaveChangesAsync();
        var intento = SubirAsync(pestana.ServiceProvider, fila.Id);
        await EsperarUnaSesionBloqueadaAsync("la subida espera a que se confirme la sustitución");
        intento.IsCompleted.Should().BeFalse();
        await tx.CommitAsync();

        var respuesta = await intento.WaitAsync(TimeSpan.FromSeconds(60));
        respuesta.Mensaje.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado.Mensaje);
        (await otra.Documentos.CountAsync()).Should().Be(2);
        (await emisor.Send(abrir)).Single().PendienteDeValidacion!.DocumentoId.Should().Be(segundo.Id);
        (await SubirAsync(pestana.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
    }

    private sealed class VeredictoDelOriginal : ILectorVeredictosTec
    {
        public VeredictoTecDto? Fila { get; set; }
        public async Task<IReadOnlyList<VeredictoConEnlaceTec>> VeredictosConEnlacesAsync(CancellationToken cancellationToken = default) =>
            (await VeredictosAsync(cancellationToken)).Select(v => new VeredictoConEnlaceTec(v, null)).ToList();
        public Task<IReadOnlyList<VeredictoTecDto>> VeredictosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VeredictoTecDto>>(Fila is { } fila ? [fila] : []);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_correccion_desde_otra_pestana_no_pisa_la_nueva_version_pendiente(bool? incompleto)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        var lector = new VeredictoDelOriginal();
        await using var proveedor = Aplicacion(Tec, servicios =>
        {
            if (incompleto.HasValue)
                servicios.AddSingleton<ILectorVeredictosTec>(lector);
        });
        await using (var alta = proveedor.CreateAsyncScope())
            (await SubirAsync(alta.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);

        await using var pestana = proveedor.CreateAsyncScope();
        var emisor = pestana.ServiceProvider.GetRequiredService<ISender>();
        var original = (await emisor.Send(new ObtenerRequerimientosTecQuery())).Single().PendienteDeValidacion!;
        if (incompleto is { } completar)
            lector.Fila = new(fila.ContratoAccesoId, original.DocumentoId, fila.TipoDocumentoId, EstadoVeredictoTec.Rechazada,
                completar ? CaeManager.Domain.Inbound.EvidenciasInbound.CausaRechazoEvidenciaInbound.Incompleto : null,
                null, DateTime.UtcNow, Hoy, Hoy.AddYears(1), false);
        var plan = await emisor.Send(new ObtenerPlanDocumentalTecQuery(fila.ContratoAccesoId));
        var tarea = plan!.Sujetos.Single().Requerimientos.Single();
        var visto = tarea.OriginalParaCorreccion!;
        visto.DocumentoId.Should().Be(original.DocumentoId);
        if (incompleto is null)
            visto.Should().Be(original);
        else
        {
            tarea.Tarea.Should().Be(incompleto.Value ? TareaDocumentalTec.Completar : TareaDocumentalTec.Corregir);
            visto.Rechazo!.EsIncompleto.Should().Be(incompleto.Value);
        }
        tarea.TipoDocumentoId.Should().Be(fila.TipoDocumentoId);
        await using (var segunda = proveedor.CreateAsyncScope())
            (await SubirAsync(segunda.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);

        var intento = await emisor.Send(new SubirDocumentoRequerimientoTecCommand(
            fila.ContratoAccesoId, fila.TipoDocumentoId, fila.Sujeto, fila.SujetoId,
            Hoy, Hoy.AddYears(1), $"{Tec.Id:N}/correccion.pdf", null)
        {
            Corregir = visto
        });

        intento.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        await using var lectura = Runtime(Tec);
        var documentos = await lectura.Documentos.AsNoTracking().ToListAsync();
        documentos.Should().HaveCount(2);
        documentos.Single(d => d.SustituidoEnUtc == null).Id.Should().NotBe(visto!.DocumentoId);
        var historial = new ObtenerHistorialDocumentalTecQuery(fila.ContratoAccesoId, fila.Id);
        var versiones = await emisor.Send(historial);
        versiones.Select(v => v.DocumentoId).Should().Equal(documentos.Single(d => d.SustituidoEnUtc == null).Id, visto.DocumentoId);
        versiones[0].SustituidoEnUtc.Should().BeNull();
        versiones[1].SustituidoEnUtc.Should().NotBeNull();
        versiones.Should().OnlyContain(v => v.ConArchivo);
        (await emisor.Send(historial with { ContratoAccesoId = fila.SujetoId })).Should().BeEmpty();
        (await emisor.Send(historial with { RequerimientoId = visto.DocumentoId })).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_clave_propia_vigente_o_del_historial_no_corrige_fechas_ni_crea_otra_version(bool delHistorial)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        var observador = new ObservadorDePublicacion(() => Runtime(Tec));
        await using var proveedor = Aplicacion(Tec, servicios =>
            servicios.AddSingleton<INotificationHandler<DocumentacionCambiadaEvent>>(observador));
        await using (var alta = proveedor.CreateAsyncScope())
            (await SubirAsync(alta.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        var clave = _almacen.Archivos.Keys.Single();
        if (delHistorial)
        {
            await using var renovacion = proveedor.CreateAsyncScope();
            (await SubirAsync(renovacion.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        }

        await using var lectura = Runtime(Tec);
        var documentos = lectura.Documentos.AsNoTracking()
            .Select(d => new { d.Id, d.Version, d.ArchivoUrl, d.FechaEmision, d.FechaVencimiento, d.Comentarios, d.SustituidoEnUtc });
        var antes = await documentos.ToListAsync();
        (antes.Single(d => d.ArchivoUrl == clave).SustituidoEnUtc is not null).Should().Be(delHistorial);
        observador.Publicaciones.Should().HaveCount(antes.Count);
        observador.Publicaciones.Clear();
        var senalesAntes = await SenalesAsync();
        await using var intento = proveedor.CreateAsyncScope();

        var emisor = intento.ServiceProvider.GetRequiredService<ISender>();
        var visto = (await emisor.Send(new ObtenerRequerimientosTecQuery())).Single().OriginalParaCotejo;
        visto.Should().NotBeNull();

        var resultado = await emisor.Send(new SubirDocumentoRequerimientoTecCommand(
            fila.ContratoAccesoId, fila.TipoDocumentoId, fila.Sujeto, fila.SujetoId,
            Hoy.AddDays(-1), Hoy.AddYears(2), clave, "Cambio de fechas")
        { Corregir = visto });

        resultado.Error.Codigo.Should().Be("RequerimientoTec.ArchivoYaUtilizado");
        (await documentos.ToListAsync()).Should().BeEquivalentTo(antes);
        _almacen.Archivos.Should().ContainKey(clave);
        observador.Publicaciones.Should().BeEmpty();
        (await SenalesAsync()).Should().Be(senalesAntes);
    }

    [Fact]
    public async Task Retirar_la_asignacion_oculta_el_requerimiento_e_impide_renovar_con_la_clave_anterior()
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        await using var proveedor = Aplicacion(Tec);
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using (var alta = proveedor.CreateAsyncScope())
        {
            var subida = await SubirAsync(alta.ServiceProvider, fila.Id);
            subida.Resultado.Should().Be(ResultadoSubidaTec.Subido, subida.Mensaje);
        }

        await using var tec = Runtime(Tec);
        var anterior = await tec.Documentos.AsNoTracking().SingleAsync();
        var asignacion = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync();
        asignacion.Retirar(Tec.Usuario, DateTime.UtcNow);
        await tec.SaveChangesAsync();

        await using var ambito = proveedor.CreateAsyncScope();
        var emisor = ambito.ServiceProvider.GetRequiredService<ISender>();
        (await emisor.Send(new ObtenerRequerimientosTecQuery())).Should().BeEmpty();
        var llamadas = _almacen.Llamadas;
        var subidaAnterior = await SubirAsync(ambito.ServiceProvider, fila.Id);
        subidaAnterior.Resultado.Should().Be(ResultadoSubidaTec.Error);
        subidaAnterior.Mensaje.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado.Mensaje);
        _almacen.Llamadas.Should().Be(llamadas);

        var intento = await emisor.Send(new SubirDocumentoRequerimientoTecCommand(
            fila.ContratoAccesoId, fila.TipoDocumentoId, fila.Sujeto, fila.SujetoId,
            Hoy, Hoy.AddYears(2), $"{Tec.Id:N}/intento.pdf", null));
        intento.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado.Codigo);
        var actual = await tec.Documentos.AsNoTracking().SingleAsync();
        (actual.Id, actual.Version).Should().Be((anterior.Id, anterior.Version));
    }

    // Revisión Codex de la PR #568, hallazgo 1. La retirada del Tenant TEC o el rechazo del Tenant TCE ya escribieron la fila
    // de la asignación y aún no confirman cuando la subida comprueba: sin el bloqueo, la subida leería la asignación confirmada
    // de antes y guardaría. Con él, la subida espera al COMMIT y lo rechaza.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Una_retirada_o_un_rechazo_sin_confirmar_cuando_la_subida_comprueba_la_rechazan_al_confirmarse(
        bool retirada, bool conDocumento)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        await using var proveedor = Aplicacion(Tec);
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        if (conDocumento)
        {
            await using var alta = proveedor.CreateAsyncScope();
            (await SubirAsync(alta.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        }

        await using var tec = Runtime(Tec);
        var antes = await tec.Documentos.AsNoTracking().Select(d => new { d.Id, d.Version }).ToListAsync();
        var senalesAntes = await SenalesAsync();
        var asignacionId = (await tec.AsignacionesTrabajadorContratoAcceso.AsNoTracking().SingleAsync()).Id;

        await using var otra = Runtime(retirada ? Tec : Tce);
        await using var transaccion = await otra.Database.BeginTransactionAsync();
        if (retirada)
        {
            var asignacion = await otra.AsignacionesTrabajadorContratoAcceso.SingleAsync();
            asignacion.Retirar(Tec.Usuario, DateTime.UtcNow);
            await otra.SaveChangesAsync();
        }
        else
        {
            (await new DecisorAsignacionTrabajadorTceEnBase(otra)
                    .DecidirAsync(fila.ContratoAccesoId, asignacionId, confirmar: false))
                .Should().Be(RespuestaDecisionAsignacion.RechazadaTrasConfirmar);
        }

        await using var ambito = proveedor.CreateAsyncScope();
        var claveAnterior = _almacen.Archivos.Keys.SingleOrDefault();
        string? claveNueva = null;
        _almacen.AlGuardar = () => claveNueva = _almacen.Archivos.Keys.Single(k => k != claveAnterior);
        var subida = SubirAsync(ambito.ServiceProvider, fila.Id);
        await EsperarUnaSesionBloqueadaAsync("la subida espera al COMMIT de quien cambió la asignación");
        subida.IsCompleted.Should().BeFalse();
        await transaccion.CommitAsync();

        var respuesta = await subida.WaitAsync(TimeSpan.FromSeconds(60));
        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado.Mensaje);
        claveNueva.Should().NotBeNull();
        _almacen.Archivos.Should().NotContainKey(claveNueva!);
        _almacen.Archivos.Should().HaveCount(conDocumento ? 1 : 0, "solo se borra el PDF sin Documento");
        (await tec.Documentos.AsNoTracking().Select(d => new { d.Id, d.Version }).ToListAsync()).Should().BeEquivalentTo(antes);
        (await SenalesAsync()).Should().Be(senalesAntes);
    }

    // El otro orden: la subida ya comprobó la asignación y está guardando cuando llega la retirada. La retirada no puede
    // confirmarse en medio; espera a que la subida se confirme, y el resultado es el de una subida anterior a la retirada.
    [Fact]
    public async Task Una_retirada_que_llega_entre_la_comprobacion_y_el_guardado_espera_a_que_la_subida_se_confirme()
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        await using var proveedor = Aplicacion(Tec);
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        var enPausa = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seguir = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _almacen.AlAbrir = async () =>
        {
            // Dentro del alta: la asignación ya se comprobó bajo el bloqueo y el Documento aún no se ha guardado.
            _almacen.AlAbrir = null;
            enPausa.SetResult();
            await seguir.Task;
        };

        await using var ambito = proveedor.CreateAsyncScope();
        var subida = SubirAsync(ambito.ServiceProvider, fila.Id);
        await enPausa.Task.WaitAsync(TimeSpan.FromSeconds(60));

        await using var tec = Runtime(Tec);
        var asignacion = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync();
        asignacion.Retirar(Tec.Usuario, DateTime.UtcNow);
        var guardadoRetirada = tec.SaveChangesAsync();
        await EsperarUnaSesionBloqueadaAsync("la retirada espera a que la subida se confirme");
        guardadoRetirada.IsCompleted.Should().BeFalse();
        seguir.SetResult();

        var respuesta = await subida.WaitAsync(TimeSpan.FromSeconds(60));
        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido, respuesta.Mensaje);
        await guardadoRetirada.WaitAsync(TimeSpan.FromSeconds(60));
        await using var lectura = Runtime(Tec);
        (await lectura.Documentos.AsNoTracking().SingleAsync()).TrabajadorId.Should().Be(fila.SujetoId);
        (await lectura.AsignacionesTrabajadorContratoAcceso.AsNoTracking().SingleAsync()).RetiradaEnUtc.Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reasignar_espera_a_la_subida_incluso_si_la_pareja_ya_no_tiene_asignacion_vigente(bool retirada)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        await using var escritor = Runtime(Tec);
        var anterior = await escritor.AsignacionesTrabajadorContratoAcceso.SingleAsync();
        if (retirada)
        {
            anterior.Retirar(Tec.Usuario, DateTime.UtcNow);
            await escritor.SaveChangesAsync();
        }
        else
        {
            await using var tce = Runtime(Tce);
            (await new DecisorAsignacionTrabajadorTceEnBase(tce)
                .DecidirAsync(fila.ContratoAccesoId, anterior.Id, confirmar: false))
                .Should().Be(RespuestaDecisionAsignacion.RechazadaTrasConfirmar);
        }

        await using var lectura = Runtime(Tec);
        var bloqueo = new BloqueoAsignacionTrabajadorContratoEnBase(lectura);
        var dentro = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seguir = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subida = bloqueo.EjecutarConAsignacionBloqueadaAsync(fila.ContratoAccesoId, fila.SujetoId, async ct =>
        {
            dentro.SetResult();
            await seguir.Task.WaitAsync(ct);
            // La operación no puede encontrar una fila nueva tras el FOR SHARE de la pareja vacía o rechazada.
            var vigente = await lectura.AsignacionesTrabajadorContratoAcceso.AnyAsync(a =>
                a.RetiradaEnUtc == null && a.Estado != EstadoAsignacionTrabajadorContrato.Rechazada, ct);
            return vigente ? Result.Exito() : Result.Fallo(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado);
        });
        await dentro.Task.WaitAsync(TimeSpan.FromSeconds(60));

        await using var transaccion = await escritor.Database.BeginTransactionAsync();
        var repositorio = new DecisionesTenantTecRepository(escritor);
        // Paso común al alta individual y al lote, dentro de la transacción que inserta la asignación.
        var consulta = repositorio.ObtenerAsignacionVigenteAsync(fila.ContratoAccesoId, fila.SujetoId);
        try
        {
            await EsperarUnaSesionBloqueadaAsync("la reasignación espera al cerrojo de la pareja", soloConsultivo: true);
            consulta.IsCompleted.Should().BeFalse();
        }
        finally
        {
            seguir.TrySetResult();
        }
        (await subida.WaitAsync(TimeSpan.FromSeconds(60))).Error.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado);
        (await consulta).Should().BeNull();
        repositorio.AgregarAsignacion(AsignacionTrabajadorContratoAcceso.Asignar(
            Tce.Id, fila.ContratoAccesoId, anterior.CentroId, fila.SujetoId, Tec.Usuario, DateTime.UtcNow));
        await escritor.SaveChangesAsync();
        await transaccion.CommitAsync();
        (await lectura.AsignacionesTrabajadorContratoAcceso.CountAsync()).Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dos_altas_simultaneas_del_mismo_original_dejan_uno_solo_vigente_y_un_solo_evento(bool deEmpresa)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana", deEmpresa: deEmpresa);
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var proveedor = Aplicacion(Tec);
        await using var primera = proveedor.CreateAsyncScope();
        await using var segunda = proveedor.CreateAsyncScope();
        await using var lectura = Runtime(Tec);
        var tipo = await lectura.TiposDocumento.Where(t => t.Nombre == fila.TipoDocumentoNombre).Select(t => t.Id).SingleAsync();

        // El candado se retiene hasta ver esperar a las dos: ambas han leído ya el requerimiento sin original.
        var dentro = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seguir = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var retenedor = Runtime(Tec);
        var bloqueo = new BloqueoAsignacionTrabajadorContratoEnBase(retenedor);
        var retenido = bloqueo.EjecutarConLecturaReservadaAsync(async ct =>
        {
            await bloqueo.SerializarOriginalAsync(fila.SujetoId, tipo, ct);
            dentro.SetResult();
            await seguir.Task.WaitAsync(ct);
            return Result.Exito();
        });
        await dentro.Task.WaitAsync(TimeSpan.FromSeconds(60));
        var subidas = new List<Task<RespuestaSubidaTec>> { SubirAsync(primera.ServiceProvider, fila.Id) };
        try
        {
            // El almacén en memoria no admite escrituras simultáneas: la segunda empieza con la primera ya en espera.
            await EsperarUnaSesionBloqueadaAsync("la primera alta espera al candado del original", soloConsultivo: true);
            subidas.Add(SubirAsync(segunda.ServiceProvider, fila.Id));
            await EsperarUnaSesionBloqueadaAsync("las dos altas esperan al candado del original", soloConsultivo: true, sesiones: 2);
        }
        finally
        {
            seguir.TrySetResult();
        }
        (await retenido.WaitAsync(TimeSpan.FromSeconds(60))).EsExitoso.Should().BeTrue();

        var respuestas = await Task.WhenAll(subidas).WaitAsync(TimeSpan.FromSeconds(60));
        respuestas.Should().ContainSingle(r => r.Resultado == ResultadoSubidaTec.Subido);
        respuestas.Should().ContainSingle(r => r.Resultado == ResultadoSubidaTec.Error)
            .Which.Mensaje.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado.Mensaje);
        (await lectura.Documentos.AsNoTracking().SingleAsync()).TipoDocumentoId.Should().Be(tipo);
        (await lectura.EventosBandejaSalida.CountAsync(e => e.Tipo == DocumentoSubidoPorTec.TipoEstable)).Should().Be(1);
        _almacen.Archivos.Should().ContainSingle("el PDF de la subida rechazada se descarta");
    }

    // Revisión del delta: la espera se comprueba en la base y no con un temporizador. Sin el bloqueo, ninguna sesión de
    // cae_app_runtime llega a esperar y esto falla al agotar el plazo, por lenta que sea la máquina.
    private async Task EsperarUnaSesionBloqueadaAsync(string motivo, bool soloConsultivo = false, int sesiones = 1)
    {
        await using var observador = new NpgsqlConnection(Cadena);
        await observador.OpenAsync();
        await using var esperando = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND usename = 'cae_app_runtime' AND wait_event_type = 'Lock' " +
            "AND (NOT @soloConsultivo OR wait_event = 'advisory')",
            observador);
        esperando.Parameters.AddWithValue("soloConsultivo", soloConsultivo);
        var limite = DateTime.UtcNow.AddSeconds(30);
        while ((long)(await esperando.ExecuteScalarAsync())! < sesiones)
        {
            DateTime.UtcNow.Should().BeBefore(limite, motivo);
            await Task.Delay(25);
        }
    }

    // El SELECT 1 de BloqueoAsignacionTrabajadorContratoEnBase: una sentencia que falla dentro de la operación y cuyo error se
    // traga deja la transacción abortada. La operación devuelve éxito, pero la
    // subida no puede darse por hecha: tiene que fallar y no dejar nada escrito.
    [Fact]
    public async Task Una_transaccion_abortada_por_un_error_tragado_hace_fallar_la_operacion_bloqueada_sin_escribir()
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        await using var contexto = Runtime(Tec);
        var bloqueo = new BloqueoAsignacionTrabajadorContratoEnBase(contexto);
        const string nombre = "Tipo escrito antes del error tragado";

        var operar = () => bloqueo.EjecutarConAsignacionBloqueadaAsync(fila.ContratoAccesoId, fila.SujetoId, async ct =>
        {
            contexto.TiposDocumento.Add(new TipoDocumento(nombre, null, false, 9, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.SinDatosPersonales));
            await contexto.SaveChangesAsync(ct);
            try
            {
                await contexto.Database.ExecuteSqlRawAsync("SELECT 1 / 0", ct);
            }
            catch (PostgresException)
            {
            }

            return Result.Exito();
        });

        (await operar.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InFailedSqlTransaction);
        await using var lectura = Runtime(Tec);
        (await lectura.TiposDocumento.AnyAsync(t => t.Nombre == nombre)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task La_respuesta_perdida_del_COMMIT_conserva_el_PDF_y_publica_solo_tras_confirmar(
        bool renovacion, bool falloDevuelto)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        if (renovacion)
        {
            await using var inicial = Aplicacion(Tec);
            await using var alta = inicial.CreateAsyncScope();
            (await SubirAsync(alta.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        }

        async Task RetirarAsync()
        {
            await using var otra = Runtime(Tec);
            var asignacion = await otra.AsignacionesTrabajadorContratoAcceso.SingleAsync();
            asignacion.Retirar(Tec.Usuario, DateTime.UtcNow);
            await otra.SaveChangesAsync();
        }

        var perdida = new PerderRespuestaDelCommit(RetirarAsync);
        var observador = new ObservadorDePublicacion(() => Runtime(Tec));
        await using var proveedor = Aplicacion(Tec, servicios =>
        {
            servicios.AddSingleton<INotificationHandler<DocumentacionCambiadaEvent>>(observador);
            if (falloDevuelto)
                servicios.AddScoped<IBloqueoAsignacionTrabajadorContrato>(sp =>
                    new BloqueoAsignacionTrabajadorContratoEnBase(sp.GetRequiredService<CaeManagerDbContext>(),
                        new FalloTrasConfirmar(sp.GetRequiredService<ITransaccionDeComando>(), RetirarAsync)));
            else
                servicios.ConfigureDbContext<CaeManagerDbContext>(opciones => opciones.AddInterceptors(perdida));
        });
        await using var ambito = proveedor.CreateAsyncScope();
        var respuesta = await SubirAsync(ambito.ServiceProvider, fila.Id);

        await using var lectura = Runtime(Tec);
        (await lectura.AsignacionesTrabajadorContratoAcceso.SingleAsync()).RetiradaEnUtc.Should().NotBeNull();
        var documentos = await lectura.Documentos.AsNoTracking().ToListAsync();
        documentos.Should().HaveCount(renovacion ? 2 : 1);
        (await lectura.EventosBandejaSalida.Where(e => e.Tipo == DocumentoSubidoPorTec.TipoEstable)
            .Select(e => e.AgregadoId).ToListAsync()).Should().BeEquivalentTo(documentos.Select(d => d.Id));
        var vigente = documentos.Single(d => !d.EstaSustituido);
        if (!falloDevuelto)
            perdida.Confirmado.Should().Be(vigente.Id);
        _almacen.Archivos.Should().ContainKey(vigente.ArchivoUrl!);
        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido, respuesta.Mensaje);
        observador.Publicaciones.Should().Equal([(vigente.Id, true)]);
    }

    [Fact]
    public async Task Si_el_reintento_falla_con_el_primer_COMMIT_pendiente_el_PDF_sobrevive_hasta_que_se_confirma()
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var lectura = Runtime(Tec);
        var observador = new ObservadorDePublicacion(() => Runtime(Tec));
        var reintento = new ReintentoConCommitPendiente();
        await using var proveedor = Aplicacion(Tec, servicios =>
        {
            servicios.AddSingleton<INotificationHandler<DocumentacionCambiadaEvent>>(observador);
            servicios.AddSingleton<IDocumentosQueryContext>(lectura);
            servicios.AddSingleton<IBloqueoAsignacionTrabajadorContrato>(reintento);
            // El doble mantiene abierta la escritura incluso durante la consulta previa del adaptador.
            // Las tres lecturas de la instantánea usan la misma conexión de lectura independiente.
            servicios.AddSingleton<IConsentimientoLecturaQueryContext>(lectura);
            servicios.AddSingleton<ILectorRequerimientosTec>(new RequisitoQueCaduca(
                new LectorRequerimientosTecEnBase(lectura), reintento));
        });
        await using var ambito = proveedor.CreateAsyncScope();
        var escritura = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var senalesAntes = await SenalesAsync();

        // La primera escritura queda abierta hasta que el adaptador ha decidido sobre el PDF. Otra conexión
        // comprueba el Id reservado tanto al reintentar como al devolver el fallo, sin ver la fila pendiente.
        await ambito.ServiceProvider.GetRequiredService<ITransaccionDeComando>().EjecutarAsync(async ct =>
        {
            var respuesta = await SubirAsync(ambito.ServiceProvider, fila.Id);
            reintento.Rechazo.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado);
            var pendiente = await escritura.Documentos.AsNoTracking().SingleAsync(ct);
            (await lectura.Documentos.AnyAsync(ct)).Should().BeFalse();
            (await escritura.EventosBandejaSalida.SingleAsync(e => e.Tipo == DocumentoSubidoPorTec.TipoEstable, ct))
                .AgregadoId.Should().Be(pendiente.Id);
            (await lectura.EventosBandejaSalida.AnyAsync(e => e.Tipo == DocumentoSubidoPorTec.TipoEstable, ct)).Should().BeFalse();
            _almacen.Archivos.Should().ContainKey(pendiente.ArchivoUrl!);
            respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
            respuesta.Mensaje.Should().Be(
                "No se ha podido confirmar si el documento se ha guardado. Vuelve a cargar la lista y compruébalo antes de repetir la subida.");
            return Result.Exito();
        });

        var confirmado = await lectura.Documentos.SingleAsync();
        (await lectura.EventosBandejaSalida.SingleAsync(e => e.Tipo == DocumentoSubidoPorTec.TipoEstable))
            .AgregadoId.Should().Be(confirmado.Id);
        _almacen.Archivos.Should().ContainKey(confirmado.ArchivoUrl!);
        observador.Publicaciones.Should().BeEmpty();
        (await SenalesAsync()).Should().Be(senalesAntes);
    }

    private sealed class ReintentoConCommitPendiente : IBloqueoAsignacionTrabajadorContrato
    {
        public bool Reintentando { get; private set; }
        public Error? Rechazo { get; private set; }

        public async Task<Result> EjecutarConAsignacionBloqueadaAsync(
            Guid contratoAccesoId, Guid trabajadorId, Func<CancellationToken, Task<Result>> operacion,
            CancellationToken cancellationToken = default)
        {
            (await operacion(cancellationToken)).EsExitoso.Should().BeTrue();
            Reintentando = true;
            var rechazo = await operacion(cancellationToken);
            Rechazo = rechazo.Error;
            return rechazo;
        }

        public Task<Result> EjecutarConLecturaReservadaAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Esta prueba solo sube un Documento de Trabajador.");

        public Task SerializarOriginalAsync(Guid sujetoId, Guid tipoDocumentoId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class RequisitoQueCaduca(ILectorRequerimientosTec real, ReintentoConCommitPendiente intento)
        : ILectorRequerimientosTec
    {
        public Task<IReadOnlyList<RequisitoTecDto>> RequisitosAsync(CancellationToken cancellationToken = default) =>
            intento.Reintentando ? Task.FromResult<IReadOnlyList<RequisitoTecDto>>([]) : real.RequisitosAsync(cancellationToken);

        public Task<T> ConRequisitosEnInstantaneaAsync<T>(
            IConsentimientoLecturaQueryContext contexto,
            LecturaRequerimientosTec<T> lectura,
            CancellationToken cancellationToken = default) =>
            real.ConRequisitosEnInstantaneaAsync(contexto, lectura, cancellationToken);

        public Task<IReadOnlySet<DocumentoParaOtroTec>> DocumentosParaOtroAsync(CancellationToken cancellationToken = default) =>
            real.DocumentosParaOtroAsync(cancellationToken);
    }

    // EF reintenta después de un COMMIT real cuya respuesta no llega. La retirada ya es visible en el segundo intento.
    private sealed class PerderRespuestaDelCommit(Func<Task> retirar) : DbTransactionInterceptor
    {
        public Guid? Confirmado { get; private set; }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Confirmado is not null)
                return;
            var nuevo = eventData.Context!.ChangeTracker.Entries<Documento>()
                .SingleOrDefault(e => !e.Entity.EstaSustituido);
            if (nuevo is null)
                return;
            Confirmado = nuevo.Entity.Id;
            await retirar();
            throw new TimeoutException("Respuesta perdida tras confirmar la subida.");
        }
    }

    // El segundo intento devuelve un fallo sin entrar de nuevo en el delegado de escritura.
    private sealed class FalloTrasConfirmar(ITransaccionDeComando real, Func<Task> retirar) : ITransaccionDeComando
    {
        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            var resultado = await real.EjecutarAsync(operacion, cancellationToken);
            resultado.EsExitoso.Should().BeTrue();
            await retirar();
            return Result.Fallo(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado);
        }
    }

    private sealed class ObservadorDePublicacion(Func<CaeManagerDbContext> abrir) : INotificationHandler<DocumentacionCambiadaEvent>
    {
        public List<(Guid Id, bool Visible)> Publicaciones { get; } = [];

        public async Task Handle(DocumentacionCambiadaEvent notification, CancellationToken cancellationToken)
        {
            await using var lectura = abrir();
            Publicaciones.Add((notification.DocumentoId,
                await lectura.Documentos.AnyAsync(d => d.Id == notification.DocumentoId, cancellationToken)));
        }
    }

    private async Task<int> SenalesAsync()
    {
        await using var tce = Runtime(Tce);
        return await tce.SenalesInbound.CountAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Historial_documental_Tec_excluye_salud_y_otro_trabajador_del_mismo_tipo(bool salud)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana", salud);
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var db = Runtime(Tec);
        var sujeto = await db.Trabajadores.SingleAsync(t => t.Id == fila.SujetoId);
        var otro = Trabajador.DeEmpresa(sujeto.EmpresaId!.Value, "Luis", "Sierra", "32165498K");
        db.Trabajadores.Add(otro);
        await db.SaveChangesAsync();
        var tipo = await db.TiposDocumento.SingleAsync(t => t.Nombre == fila.TipoDocumentoNombre);
        var propio = Documento.DeTrabajador(sujeto.Id, tipo.Id, Hoy, VigenciaDocumento.NoCaduca, $"{Tec.Id:N}/uno.pdf");
        db.Documentos.AddRange(propio, Documento.DeTrabajador(otro.Id, tipo.Id, Hoy, VigenciaDocumento.NoCaduca, $"{Tec.Id:N}/dos.pdf"));
        // Otro tipo propio que corresponde al mismo requisito: sus documentos también son del requerimiento.
        var otroTipo = new TipoDocumento(tipo.Nombre.ToUpperInvariant(), null, false, 9, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        db.TiposDocumento.Add(otroTipo);
        var delOtroTipo = Documento.DeTrabajador(sujeto.Id, otroTipo.Id, Hoy, VigenciaDocumento.NoCaduca, $"{Tec.Id:N}/tres.pdf");
        // Y otro que corresponde por el nombre, pero de salud: no sale aunque la fila admita la subida.
        var deSalud = new TipoDocumento(tipo.Nombre.ToLowerInvariant(), null, false, 9, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
        db.TiposDocumento.Add(deSalud);
        db.Documentos.AddRange(delOtroTipo,
            Documento.DeTrabajador(sujeto.Id, deSalud.Id, Hoy, VigenciaDocumento.NoCaduca, $"{Tec.Id:N}/cuatro.pdf"));
        await db.SaveChangesAsync();
        await using var proveedor = Aplicacion(Tec);
        await using var ambito = proveedor.CreateAsyncScope();
        var consulta = new ObtenerHistorialDocumentalTecQuery(fila.ContratoAccesoId, fila.Id);
        var filas = await ambito.ServiceProvider.GetRequiredService<ISender>().Send(consulta);
        if (salud)
            filas.Should().BeEmpty();
        else
            filas.Select(v => v.DocumentoId).Should().BeEquivalentTo([propio.Id, delOtroTipo.Id]);
    }

    /// <summary>
    /// El caso completo con un tipo creado a mano en cada lado y el mismo nombre: el corriente se pide, se sube y lo lee el
    /// Tenant TCE; el de nombre médico nace protegido en los dos y la fila lo dice en vez de ofrecer la subida.
    /// </summary>
    [Theory]
    [InlineData("Curso de andamios", "Curso de andamios", true)]
    [InlineData("Curso de andamios", "CURSO DE ANDAMIOS", true)]
    [InlineData("Analítica anual", "Analítica anual", false)]
    public async Task Un_tipo_creado_a_mano_en_cada_Tenant_se_pide_se_sube_y_se_lee_salvo_si_es_medico(
        string nombre, string propio, bool legible)
    {
        var inicial = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var tipoTce = await CrearTipoAManoAsync(Tce with { Rol = Roles.Administrador }, nombre);
        await CrearTipoAManoAsync(Tec, propio);
        await using (var destino = Runtime(Tce))
        {
            var plantilla = await destino.PlantillasRequisitos.Include(p => p.Requisitos).SingleAsync();
            plantilla.AnadirRequisito(await destino.TiposDocumento.SingleAsync(t => t.Id == tipoTce), null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true,
                "Vigente", DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            await destino.SaveChangesAsync();
        }

        await using var proveedor = Aplicacion(Tec);
        await using var ambito = proveedor.CreateAsyncScope();
        var fila = (await ambito.ServiceProvider.GetRequiredService<ISender>().Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false)))
            .Single(f => f.TipoDocumentoId == tipoTce);
        fila.AdmiteSubida.Should().Be(legible);
        fila.ProblemaTipoPropio.Should().Be(legible ? null : ProblemaTipoPropioTec.DeSalud);
        if (legible)
        {
            using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
            (await SubirAsync(ambito.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        }

        await using var lector = Runtime(Tce);
        var leidos = await new LectorDocumentosInboundEnBase(lector).DocumentosAutorizadosAsync(inicial.ContratoAccesoId);
        leidos.Select(d => d.TipoDocumentoNombre).Should().Equal(legible ? [propio] : []);
        if (legible)
            CaeManager.Application.Inbound.NombreTipoDocumento.Corresponden(leidos.Single().TipoDocumentoNombre, nombre).Should().BeTrue("el Tenant TCE lo empareja con su tipo");
    }

    private async Task<Guid> CrearTipoAManoAsync(Sesion administrador, string nombre)
    {
        await using var proveedor = Aplicacion(administrador);
        await using var ambito = proveedor.CreateAsyncScope();
        var resultado = await ambito.ServiceProvider.GetRequiredService<ISender>().Send(new CrearTipoDocumentoCommand(
            nombre, null, false, 5, AmbitoAplicacion.Trabajador, RequisitoDocumental.No, NaturalezaJuridica.RequisitoCliente,
            null, null, null, null, null, []));
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : string.Empty);
        return resultado.Valor;
    }

    /// <summary>
    /// La aceptación de un certificado de aptitud no llega a la Empresa contratista: su fila sigue a la espera y puede subir otro.
    /// La evidencia que el Tenant TCE ya aceptó es una copia suya y la sustitución no la toca.
    /// </summary>
    [Fact]
    public async Task Con_la_aptitud_ya_aceptada_por_el_Tce_la_subida_prospera_y_su_evidencia_no_cambia()
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana", salud: true);
        await using var proveedor = Aplicacion(Tec);
        Guid originalId;
        using (AmbitoTenantExplicito.Establecer(Tec.Id))
        {
            await using var alta = proveedor.CreateAsyncScope();
            (await SubirAsync(alta.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
            await using var lectura = Runtime(Tec);
            originalId = (await lectura.Documentos.AsNoTracking().SingleAsync()).Id;
        }

        async Task<RequerimientoTecDto> LeerFilaAsync()
        {
            using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
            await using var consulta = proveedor.CreateAsyncScope();
            var filas = await consulta.ServiceProvider.GetRequiredService<ISender>().Send(new ObtenerRequerimientosTecQuery());
            return filas.Single(f => f.Id == fila.Id);
        }

        var sinEvidencia = await LeerFilaAsync();

        await using var destino = Runtime(Tce);
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(fila.ContratoAccesoId, Tec.Id, originalId, Guid.NewGuid()), fila.TipoDocumentoId,
            new EvidenciaInbound.Sujeto(fila.SujetoId, "Ana Norte", "12345678Z"), Hoy.AddMonths(-2), Hoy.AddMonths(6), true,
            ConclusionAptitud.Apto,
            new EvidenciaInbound.ArchivoCopiado($"{Tce.Id:N}/evidencias/{Guid.NewGuid():N}.pdf", new string('a', 64)),
            Tce.Usuario, DateTime.UtcNow);
        destino.EvidenciasInbound.Add(evidencia);
        await destino.SaveChangesAsync();

        // La aceptación no cambia nada de lo que la Empresa contratista recibe.
        var trasAceptar = await LeerFilaAsync();
        trasAceptar.Veredicto.Should().BeNull();
        trasAceptar.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        trasAceptar.OriginalParaCotejo.Should().NotBeNull().And.BeEquivalentTo(sinEvidencia.OriginalParaCotejo);

        using (AmbitoTenantExplicito.Establecer(Tec.Id))
        {
            await using var sustitucion = proveedor.CreateAsyncScope();
            (await SubirAsync(sustitucion.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
            await using var lectura = Runtime(Tec);
            (await lectura.Documentos.AsNoTracking().SingleAsync(d => d.SustituidoEnUtc == null)).Id.Should().NotBe(originalId);
        }

        // El escenario ya siembra otra evidencia: se relee la de esta prueba.
        var despues = await destino.EvidenciasInbound.AsNoTracking().SingleAsync(e => e.Id == evidencia.Id);
        (despues.Id, despues.DocumentoOrigenId, despues.Estado).Should().Be((evidencia.Id, originalId, evidencia.Estado));
    }

    [Fact]
    public async Task La_comprobacion_del_general_espera_al_especifico_que_aun_no_se_ha_confirmado()
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var general = Runtime(Tec);
        await using var transaccion = await general.Database.BeginTransactionAsync();
        var tipo = await general.TiposDocumento.Where(t => t.Nombre == fila.TipoDocumentoNombre).Select(t => t.Id).SingleAsync();
        await using var especifico = Runtime(Tec);
        var bloqueo = new BloqueoAsignacionTrabajadorContratoEnBase(especifico);
        Task<bool>? comprobacion = null;
        var resultado = await bloqueo.EjecutarConLecturaReservadaAsync(async ct =>
        {
            await bloqueo.SerializarOriginalAsync(fila.SujetoId, tipo, ct);
            especifico.Documentos.Add(Documento.DeTrabajador(fila.SujetoId, tipo, Hoy, VigenciaDocumento.NoCaduca,
                $"{Tec.Id:N}/especifico.pdf", destinatario: new DestinatarioDocumento(Tce.Id)));
            await especifico.SaveChangesAsync(ct);
            comprobacion = new DocumentoRepository(general).HayEspecificoEnUsoAsync(tipo, fila.SujetoId, null, ct);
            await EsperarUnaSesionBloqueadaAsync("la comprobación espera al original", soloConsultivo: true);
            return Result.Exito();
        });
        resultado.EsExitoso.Should().BeTrue();
        (await comprobacion!.WaitAsync(TimeSpan.FromSeconds(60))).Should().BeTrue();
    }

    [Theory]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro)]
    public async Task El_alta_y_la_renovacion_conservan_el_destinatario_sin_sustituir_otro_original(AmbitoDocumentoRequisito pedido)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana", pedido: pedido);
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var db = Runtime(Tec);
        var centro = await db.AsignacionesTrabajadorContratoAcceso.Select(a => a.CentroId).SingleAsync();
        var destino = new DestinatarioDocumento(Tce.Id, pedido == AmbitoDocumentoRequisito.EspecificoCentro ? centro : null);
        fila.DestinoPropuesto.Should().Be(destino);

        var tipo = await db.TiposDocumento.SingleAsync(t => t.Nombre == fila.TipoDocumentoNombre);
        var general = Documento.DeTrabajador(fila.SujetoId, tipo.Id, Hoy, VigenciaDocumento.NoCaduca, $"{Tec.Id:N}/general.pdf");
        var ajeno = Documento.DeTrabajador(fila.SujetoId, tipo.Id, Hoy, VigenciaDocumento.NoCaduca, $"{Tec.Id:N}/otro.pdf",
            destinatario: new DestinatarioDocumento(Tce.Id, Guid.NewGuid()));
        db.Documentos.AddRange(general, ajeno);
        await db.SaveChangesAsync();

        await using var proveedor = Aplicacion(Tec);
        await using (var obsoleta = proveedor.CreateAsyncScope())
            (await SubirAsync(obsoleta.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Error);
        for (var entrega = 0; entrega < 2; entrega++)
        {
            await using var ambito = proveedor.CreateAsyncScope();
            var respuesta = await SubirAsync(ambito.ServiceProvider, fila.Id, destino: destino);
            respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido, respuesta.Mensaje);
        }

        var originales = await db.Documentos.AsNoTracking().ToListAsync();
        originales.Should().HaveCount(4);
        originales.Where(d => d.Id == general.Id || d.Id == ajeno.Id).Should().HaveCount(2)
            .And.OnlyContain(d => d.SustituidoEnUtc == null);
        var propios = originales.Where(d => d.Destinatario == destino).ToArray();
        propios.Should().HaveCount(2);
        propios.Single(d => d.SustituidoEnUtc != null).SustituidoPorDocumentoId.Should().Be(propios.Single(d => d.SustituidoEnUtc == null).Id);
        await ComprobarHistorialAsync();

        // La baja impide nuevas subidas, pero no cambia el destinatario de las versiones entregadas.
        using (AmbitoTenantExplicito.Establecer(Tce.Id))
        await using (var tce = Runtime(Tce))
            (await tce.Centros.Where(c => c.Id == centro)
                .ExecuteUpdateAsync(c => c.SetProperty(x => x.EstaEliminado, true).SetProperty(x => x.EliminadoEnUtc, DateTime.UtcNow))).Should().Be(1);

        await ComprobarHistorialAsync();

        async Task ComprobarHistorialAsync()
        {
            await using var consulta = proveedor.CreateAsyncScope();
            var historial = await consulta.ServiceProvider.GetRequiredService<ISender>()
                .Send(new ObtenerHistorialDocumentalTecQuery(fila.ContratoAccesoId, fila.Id));
            historial.Select(v => v.DocumentoId).Should().BeEquivalentTo(propios.Select(d => d.Id));
        }
    }

    private async Task<RequerimientoTecDto> PrepararAsync(
        Sesion tce, Sesion tec, string zona, string nombre, bool salud = false, bool deEmpresa = false,
        AmbitoDocumentoRequisito pedido = AmbitoDocumentoRequisito.GeneralTec)
    {
        TipoDocumento Seguro() => new("Seguro de responsabilidad civil", null, false, 1, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        var acceso = await SembrarAccesoAsync(tce, tec, zona, nombre);
        await using (var destino = Runtime(tce))
        {
            if (salud)
                await destino.TiposDocumento.Where(t => t.Id == acceso.Tipo)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.Nombre, TipoDocumento.NombreCertificadoAptitud));
            var tipo = await destino.TiposDocumento.SingleAsync(t => t.Id == acceso.Tipo);
            var plantilla = PlantillaRequisitos.ParaCentro(acceso.Contrato.CentroId);
            plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true,
                "Vigente", DestinatarioRequisito.Todos, TiposContratacion.Todos, [], pedido));
            if (deEmpresa)
            {
                var seguro = Seguro();
                destino.TiposDocumento.Add(seguro);
                plantilla.AnadirRequisito(seguro, null, new AtributosRequisito(
                    OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true,
                    "Vigente", DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            }
            destino.PlantillasRequisitos.Add(plantilla);
            await destino.SaveChangesAsync();
        }
        await using (var origen = Runtime(tec))
        {
            if (deEmpresa)
                origen.TiposDocumento.Add(Seguro());
            var tipoTec = new TipoDocumento(salud ? TipoDocumento.NombreCertificadoAptitud : "Formación PRL", null, false, 0, AmbitoAplicacion.Trabajador,
                sensibilidad: salud ? SensibilidadDocumental.CategoriaEspecialSalud : SensibilidadDocumental.DatosPersonales);
            if (salud)
                tipoTec.EstablecerSoloConclusionAptitud(true);
            origen.TiposDocumento.Add(tipoTec);
            origen.ParametrosSistema.Add(new ParametroSistema(30, 7));
            origen.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(tec.Usuario, "v1", DateTime.UtcNow, await origen.Empresas.Where(e => e.EsPropia && !e.EstaEliminado).Select(e => e.Id).SingleAsync()));
            origen.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(tce.Id, tec.Usuario, DateTime.UtcNow));
            await origen.SaveChangesAsync();
        }

        await using var proveedor = Aplicacion(tec);
        await using var ambito = proveedor.CreateAsyncScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var filas = await ambito.ServiceProvider.GetRequiredService<ISender>().Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false));
        filas.Should().HaveCount(deEmpresa ? 2 : 1);
        var fila = filas.Single(f => f.Sujeto == SujetoRequerimientoTec.Trabajador);
        (fila.ContratoAccesoId, fila.TipoDocumentoId, fila.SujetoId).Should().Be((acceso.Contrato.Id, acceso.Tipo, acceso.Trabajador));
        if (deEmpresa)
            fila = filas.Single(f => f.Sujeto == SujetoRequerimientoTec.Empresa);
        fila.AdmiteSubida.Should().BeTrue();
        return fila;
    }

    /// <summary>
    /// Sube como un circuito que ha abierto la lista. Si la prueba no la abrió antes, se abre aquí: el comando nunca acepta
    /// una subida sin lo que observó quien sube.
    /// </summary>
    private async Task<RespuestaSubidaTec> SubirAsync(IServiceProvider servicios, Guid requerimiento, CancellationToken ct = default,
        DestinatarioDocumento? destino = null)
    {
        if (servicios.GetRequiredService<ReferenciasCorreccionTec>().Buscar(requerimiento) is null)
            await servicios.GetRequiredService<ISender>().Send(new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true), ct);
        using var pdf = new PdfDocument();
        pdf.AddPage();
        using var contenido = new MemoryStream();
        pdf.Save(contenido, false);
        var bytes = contenido.ToArray();
        var subida = ActivatorUtilities.CreateInstance<SubidaDocumentoTenantTecConBackend>(servicios);
        return await subida.SubirAsync(new(requerimiento,
            [new ArchivoSubidaTec("formacion.pdf", bytes.Length, _ => new MemoryStream(bytes))],
            Hoy, Hoy.AddYears(1), null)
        { DestinoVisto = destino }, ct);
    }

    private ServiceProvider Aplicacion(Sesion sesion, Action<IServiceCollection>? configurar = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = Cadena,
            ["ConnectionStrings:CaeManagerDbRuntime"] = BaseDatosPostgresDePruebas.CadenaComoRuntime(Cadena),
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["AlmacenamientoArchivos:Ruta"] = Path.Combine(Path.GetTempPath(), $"subida-tec-{Guid.NewGuid():N}")
        });
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
        // Aquí el ensamblado de entrada es el de pruebas. El modo de proceso aparte vive en la web.
        builder.Services.AddSingleton(new OpcionesProcesoHerramientasPdf
        {
            RutaEnsamblado = typeof(SubidaDocumentoTenantTecConBackend).Assembly.Location,
        });
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddLocalization();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddScoped<IClienteActivoSeleccionado, SinTenantSeleccionado>();
        builder.Services.AddSingleton<ICurrentUserService>(sesion.UsuarioActual);
        builder.Services.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = sesion.Id });
        builder.Services.AddSingleton<IActorAuditoria>(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(sesion.Usuario)));
        builder.Services.AddSingleton<IAlcanceDatosService>(new AlcanceDatosServiceFalso());
        builder.Services.AddSingleton<IEmailService>(new ArnesPilotoOutbound.EspiaDeCorreo());
        builder.Services.AddSingleton<IFileStorageService>(_almacen);
        configurar?.Invoke(builder.Services);
        return builder.Services.BuildServiceProvider();
    }
}

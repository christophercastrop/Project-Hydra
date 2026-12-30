using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Identity;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Cambiar_el_numero_con_el_visor_abierto_exige_recargar_antes_de_validar(bool firme, bool enCurso)
    {
        await using var tce = AbrirContexto();
        var documento = firme ? _aptitudMarcada : _formacion;
        var huella = firme ? HuellaAptitud : HuellaOriginal;
        var fila = (await new LectorDocumentosInboundEnBase(tce).DocumentosAutorizadosAsync(_contrato.Id))
            .Single(d => d.DocumentoId == documento);
        var vista = new NumeroIdentidadVisto(fila.TrabajadorDni);

        async Task<CaeManager.Domain.Common.Result<Guid>> ValidarAsync(NumeroIdentidadVisto numero) =>
            firme
                ? await CrearRegistro(tce, tce).Handle(new(_contrato.Id, documento, _tipoAptitudX,
                    ConclusionAptitud.Apto, Vistas(documento), HuellaVista: huella)
                { IdentidadVista = numero, Visualizacion = new(_usuarioLector, documento, huella) }, default)
                : await RegistroPrevio(tce).Handle(new(_contrato.Id, documento, _tipoFormacionX, Vistas(documento), huella)
                { IdentidadVista = numero, Visualizacion = new(_usuarioLector, documento, huella) }, default);

        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        await using var cambio = await tec.Database.BeginTransactionAsync();
        var ana = await tec.Trabajadores.SingleAsync(t => t.Id == _ana);
        ana.CorregirDocumentoIdentidad("X1234567L");
        await tec.SaveChangesAsync();

        // En curso, los listados todavía devuelven el número visto. Solo el cotejo tras esperar
        // por la ficha del Trabajador puede detectar el cambio.
        var pendiente = enCurso ? ValidarAsync(vista) : null;
        var espero = pendiente is null || await EsperaAlBloqueanteAsync(Pid(tec), pendiente);
        await cambio.CommitAsync();
        var resultado = await (pendiente ?? ValidarAsync(vista));
        espero.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await tce.VeredictosInbound.AnyAsync()).Should().BeFalse();
        (await tce.EvidenciasInbound.AnyAsync()).Should().BeFalse();
        (await ValidarAsync(new("x-123.4567 l"))).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cambiar_el_numero_con_validacion_sin_aplicar_devuelve_el_documento_a_la_cola(bool suspender)
    {
        await using var tce = AbrirContexto();
        var ajuste = ConfiguracionInboundTenant.PorOmision();
        ajuste.CambiarRevalidacionIdentidad(_cliente, true, _usuarioLector, DateTime.UtcNow);
        tce.ConfiguracionesInboundTenant.Add(ajuste);
        await tce.SaveChangesAsync();

        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        var plazo = VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1);
        await reloj.AvanzarAsync(-plazo);
        var comando = new RegistrarVeredictoInboundCommand(_contrato.Id, _formacion, _tipoFormacionX,
            Vistas(_formacion), HuellaOriginal)
        { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) };
        var alta = await RegistroPrevio(tce, Alcance(), reloj: reloj).Handle(comando, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        (await tce.EvidenciasInbound.AnyAsync()).Should().BeFalse();

        var contrato = await tce.ContratosAcceso.SingleAsync(c => c.Id == _contrato.Id);
        if (suspender)
        {
            contrato.Suspender();
            await tce.SaveChangesAsync();
        }
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var ana = await tec.Trabajadores.SingleAsync(t => t.Id == _ana);
        ana.CorregirDocumentoIdentidad("X1234567L");
        await tec.SaveChangesAsync();
        if (suspender)
        {
            contrato.Reanudar();
            await tce.SaveChangesAsync();
        }

        await reloj.AvanzarAsync(plazo);
        await using var db = AbrirContexto();
        var resultado = await CrearMaterializacion(db, db, reloj).Handle(
            new MaterializarVeredictosInboundCommand(alta.Valor), CancellationToken.None);
        resultado.Valor.Should().Be(0);
        var veredicto = await db.VeredictosInbound.AsNoTracking().SingleAsync(v => v.Id == alta.Valor);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        (await db.EvidenciasInbound.AnyAsync()).Should().BeFalse();
        var cola = new ObtenerColaValidacionInboundQueryHandler(db, Alcance(), Usuario(), new LectorDocumentosInboundEnBase(db),
            db, db, db, db, db, new AutorizacionInboundQuePermite(), db);
        (await cola.Handle(new(), CancellationToken.None)).Select(p => p.DocumentoOrigenId).Should().Contain(_formacion);
    }

    [Theory]
    [InlineData("vigente")]
    [InlineData("suspensión")]
    [InlineData("consentimiento")]
    [InlineData("asignación")]
    [InlineData("revocación para el Tenant lector")]
    [InlineData("baja lógica")]
    public async Task Cambiar_el_numero_incluso_sin_lectura_exige_revisar_la_formacion_tras_regenerar_el_carne(string caso)
    {
        var (formacion, portero, carne) = await PrepararEntradaAutorizadaAsync();
        await PedirCertificadoAsync();
        await using (var alta = Contexto(_lector.Id))
        {
            var ajuste = ConfiguracionInboundTenant.PorOmision();
            ajuste.CambiarRevalidacionIdentidad(_cliente, true, _usuarioLector, DateTime.UtcNow);
            alta.ConfiguracionesInboundTenant.Add(ajuste);
            await alta.SaveChangesAsync();
        }

        var antes = await LeerEvidenciaAsync(formacion);
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var pendientes = ((IEvidenciasInboundQueryContext)tce).PendientesDeIdentidad!;
        var ana = await tec.Trabajadores.SingleAsync(t => t.Id == _ana);
        switch (caso)
        {
            case "baja lógica":
                ana.MarcarComoEliminado(_usuarioContratista);
                await tec.SaveChangesAsync();
                break;
            case "suspensión":
                (await tce.ContratosAcceso.SingleAsync(c => c.Id == _contrato.Id)).Suspender();
                await tce.SaveChangesAsync();
                break;
            case "consentimiento":
                (await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento))
                    .Revocar(_usuarioContratista, DateTime.UtcNow);
                await tec.SaveChangesAsync();
                break;
            case "asignación":
                (await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.TrabajadorId == _ana && a.RetiradaEnUtc == null))
                    .Retirar(_usuarioContratista, DateTime.UtcNow);
                await tec.SaveChangesAsync();
                break;
            case "revocación para el Tenant lector":
                tec.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(_lector.Id, _usuarioContratista, DateTime.UtcNow));
                await tec.SaveChangesAsync();
                break;
        }

        ana.CorregirDocumentoIdentidad("X1234567L");
        await tec.SaveChangesAsync();
        if (caso != "vigente")
        {
            (await pendientes.AnyAsync()).Should().BeFalse("el cambio no se revela durante la interrupción");
            (await tce.EvidenciasInbound.AsNoTracking().SingleAsync(e => e.Id == formacion)).Version.Should().Be(antes.Version);
        }

        switch (caso)
        {
            case "baja lógica":
                ana.Restaurar();
                await tec.SaveChangesAsync();
                break;
            case "suspensión":
                (await tce.ContratosAcceso.SingleAsync(c => c.Id == _contrato.Id)).Reanudar();
                await tce.SaveChangesAsync();
                break;
            case "consentimiento":
                tec.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(_usuarioContratista, "v1", DateTime.UtcNow));
                await tec.SaveChangesAsync();
                break;
            case "asignación":
                tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                    _lector.Id, _contrato.Id, _contrato.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
                await tec.SaveChangesAsync();
                (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id)).Should().Be(1);
                break;
            case "revocación para el Tenant lector":
                (await tec.RevocacionesLecturaTenantTce.SingleAsync(r => r.TenantTceId == _lector.Id))
                    .Restablecer(_usuarioContratista, DateTime.UtcNow);
                await tec.SaveChangesAsync();
                break;
        }

        await RegistrarAsync(_aptitudMarcada, _tipoAptitudX, ConclusionAptitud.Apto, numeroVisto: "X1234567L");
        await using var gestion = Contexto(_lector.Id, _usuarioLector);
        (await RegenerarAsync(gestion, carne, gestion)).Valor.Should().Be(2);
        var actual = await gestion.CredencialesAcceso.AsNoTracking().SingleAsync(c => c.Serie == 2);
        var fila = (await new EvaluadorAptitudInbound(gestion, gestion, gestion, gestion, Alcance())
            .EvaluarAsync(_contrato.CentroId, null, default)).Trabajadores.Single(t => t.Dto.TrabajadorId == _ana);
        fila.RequiereReemision.Should().BeFalse();
        fila.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        (await EntrarAsync(porteria, portero, actual)).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);

        (await pendientes.ToListAsync()).Should().Equal(formacion);
        var revision = await LeerEvidenciaAsync(formacion);
        revision.PendientePorIdentidad.Should().BeTrue();
        revision.Version.Should().NotBe(antes.Version);
        var orden = new ValidarEvidenciaInboundCommand(formacion, Vistas(_formacion), antes.Version) { PorCambioDeIdentidad = true, IdentidadVista = new("X1234567L") };
        var handler = CrearRevalidacion(tce, tce);
        (await handler.Handle(orden, default)).EsFallido.Should().BeTrue();
        var obsoleta = orden with { VersionVista = revision.Version, IdentidadVista = new(antes.SujetoDocumentoIdentidad) };
        (await handler.Handle(obsoleta, default)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await pendientes.AnyAsync()).Should().BeTrue();
        (await handler.Handle(orden with { VersionVista = revision.Version }, default)).EsExitoso.Should().BeTrue();
        (await pendientes.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task El_Apto_posterior_en_revision_de_identidad_no_levanta_el_No_apto_aunque_el_certificado_no_sea_obligatorio()
    {
        var (formacion, _, _) = await PrepararEntradaAutorizadaAsync();
        await PedirCertificadoAsync();
        var negativo = await InsertarMedicaAsync(ConclusionAptitud.NoApto, _ana, 2);
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var tipo = await tec.Documentos.Where(d => d.Id == _aptitudMarcada).Select(d => d.TipoDocumentoId).SingleAsync();
        var nuevo = Documento.DeTrabajador(_ana, tipo, _hoy.AddMonths(-1), VigenciaDocumento.VenceEl(_hoy.AddMonths(1)),
            $"{_contratista.Id:N}/{Guid.NewGuid():N}.pdf");
        tec.Documentos.Add(nuevo);
        await tec.SaveChangesAsync();
        var positivo = await InsertarMedicaAsync(ConclusionAptitud.Apto, _ana, 1, nuevo.Id, nuevo.FechaVencimiento);
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        async Task<AptoHoyDto> AptitudAsync() =>
            (await new EvaluadorAptitudInbound(tce, tce, tce, tce, Alcance()).EvaluarAsync(_contrato.CentroId, null, default))
                .Trabajadores.Single(t => t.Dto.TrabajadorId == _ana).Dto;
        (await AptitudAsync()).Estado.Should().Be(EstadoAptitudInbound.Apto);

        await using (var alta = Contexto(_lector.Id))
        {
            var ajuste = ConfiguracionInboundTenant.PorOmision();
            ajuste.CambiarRevalidacionIdentidad(_cliente, true, _usuarioLector, DateTime.UtcNow);
            alta.ConfiguracionesInboundTenant.Add(ajuste);
            await alta.SaveChangesAsync();
        }
        var ana = await tec.Trabajadores.SingleAsync(t => t.Id == _ana);
        var original = ana.Dni!;
        ana.CorregirDocumentoIdentidad("X1234567L");
        await tec.SaveChangesAsync();
        ana.CorregirDocumentoIdentidad(original);
        await tec.SaveChangesAsync();

        // Aislamos el bloqueo personal. La formación obligatoria vuelve a acreditar y el DNI coincide.
        var orden = new ValidarEvidenciaInboundCommand(formacion, Vistas(_formacion), (await LeerEvidenciaAsync(formacion)).Version)
        {
            PorCambioDeIdentidad = true,
            IdentidadVista = new(original),
        };
        (await CrearRevalidacion(tce, tce).Handle(orden, default)).EsExitoso.Should().BeTrue();
        var pendientes = ((IEvidenciasInboundQueryContext)tce).PendientesDeIdentidad!;
        (await pendientes.Distinct().ToListAsync()).Should().BeEquivalentTo([negativo, positivo]);
        var aptitud = await AptitudAsync();
        aptitud.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        aptitud.Causa.Should().Be(CausaNoAptitudInbound.NoAcreditado,
            "el bloqueo de salud debe prevalecer aunque el carné también requiera reemisión");
    }

    [Theory]
    [InlineData(ConclusionAptitud.Apto)]
    [InlineData(ConclusionAptitud.AptoConRestricciones)]
    public async Task La_correccion_favorable_en_revision_no_cierra_la_cadena_del_No_apto(ConclusionAptitud conclusion)
    {
        var (formacion, portero, carne) = await PrepararEntradaAutorizadaAsync();
        await PedirCertificadoAsync();
        var negativo = await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: true, documento: _aptitudMarcada);
        var correccion = await ConclusionAsync(conclusion, rechazada: false, corrige: negativo);
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        async Task<AptitudTrabajadorEvaluada> EvaluarAsync() =>
            (await new EvaluadorAptitudInbound(tce, tce, tce, tce, Alcance()).EvaluarAsync(_contrato.CentroId, _ana, default))
                .Trabajadores.Single(t => t.Dto.TrabajadorId == _ana);
        (await EvaluarAsync()).Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);

        await using var destino = Contexto(_lector.Id);
        var ajuste = ConfiguracionInboundTenant.PorOmision();
        ajuste.CambiarRevalidacionIdentidad(_cliente, true, _usuarioLector, DateTime.UtcNow);
        destino.ConfiguracionesInboundTenant.Add(ajuste);
        await destino.SaveChangesAsync();
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var ana = await tec.Trabajadores.SingleAsync(t => t.Id == _ana);
        var original = ana.Dni!;
        ana.CorregirDocumentoIdentidad("X1234567L");
        await tec.SaveChangesAsync();
        ana.CorregirDocumentoIdentidad(original);
        await tec.SaveChangesAsync();
        var orden = new ValidarEvidenciaInboundCommand(formacion, Vistas(_formacion), (await LeerEvidenciaAsync(formacion)).Version)
        {
            PorCambioDeIdentidad = true,
            IdentidadVista = new(original),
        };
        (await CrearRevalidacion(tce, tce).Handle(orden, default)).EsExitoso.Should().BeTrue();
        var pendientes = ((IEvidenciasInboundQueryContext)tce).PendientesDeIdentidad!;
        (await pendientes.Distinct().ToListAsync()).Should().Equal(correccion);

        var vigente = await destino.CredencialesAcceso.SingleAsync(c => c.Id == carne.Id);
        vigente.Regenerar("Ana Pérez", original, _usuarioLector, DateTime.UtcNow);
        await destino.SaveChangesAsync();
        var fila = await EvaluarAsync();
        fila.RequiereReemision.Should().BeFalse();
        fila.Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        fila.Dto.Causa.Should().Be(CausaNoAptitudInbound.NoAcreditado);
        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        (await EntrarAsync(porteria, portero, vigente)).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);

        // Un certificado nuevo y posterior sí puede levantar el bloqueo por la vía ordinaria.
        await InsertarMedicaAsync(ConclusionAptitud.Apto, _ana, 1, await OtroOriginalAsync(), _hoy.AddYears(1));
        (await EvaluarAsync()).Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
        (await EntrarAsync(porteria, portero, vigente)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Reasignar_permite_resolver_la_revision_aunque_otro_contrato_del_mismo_cliente_empresarial_avanzara()
    {
        var primera = await RegistrarAsync(_formacion, _tipoFormacionX);
        var centro = new Centro(_cliente, _cliente, "Segundo Centro del mismo Cliente empresarial");
        var segundo = ContratoAcceso.Crear(_cliente, centro.Id, _contrato.EmpresaContratistaId, _hoy.AddDays(-10), null, null);
        segundo.VincularTenantContratista(_contratista.Id);
        await using (var alta = Contexto(_lector.Id))
        {
            var ajuste = ConfiguracionInboundTenant.PorOmision();
            ajuste.CambiarRevalidacionIdentidad(_cliente, true, _usuarioLector, DateTime.UtcNow);
            alta.ConfiguracionesInboundTenant.Add(ajuste);
            alta.Centros.Add(centro);
            alta.ContratosAcceso.Add(segundo);
            await alta.SaveChangesAsync();
            await PedidosDelCentroDePrueba.PedirAsync(alta, centro.Id, _pedidos);
        }

        async Task AsignarYConfirmarAsync(ContratoAcceso contrato)
        {
            await using var origen = Contexto(_contratista.Id, _usuarioContratista);
            origen.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, contrato.Id, contrato.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
            await origen.SaveChangesAsync();
            (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id)).Should().Be(1);
        }

        await AsignarYConfirmarAsync(segundo);
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var registro = await CrearRegistro(tce, tce).Handle(
            new(segundo.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion), HuellaVista: HuellaOriginal)
            { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
        registro.EsExitoso.Should().BeTrue();
        var segunda = registro.Valor;
        var pendientes = ((IEvidenciasInboundQueryContext)tce).PendientesDeIdentidad!;
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var ana = await tec.Trabajadores.SingleAsync(t => t.Id == _ana);
        var original = ana.Dni!;
        ana.CorregirDocumentoIdentidad("X1234567L");
        await tec.SaveChangesAsync();
        (await pendientes.ToListAsync()).Should().BeEquivalentTo([primera, segunda]);
        var versionPrimera = (await LeerEvidenciaAsync(primera)).Version;
        var versionSegunda = (await LeerEvidenciaAsync(segunda)).Version;

        var asignacion = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a =>
            a.ContratoAccesoId == _contrato.Id && a.TrabajadorId == _ana);
        asignacion.Retirar(_usuarioContratista, DateTime.UtcNow);
        await tec.SaveChangesAsync();
        ana.CorregirDocumentoIdentidad(original);
        await tec.SaveChangesAsync();
        (await tce.EvidenciasInbound.AsNoTracking().Where(e => e.Id == primera)
            .Select(e => e.Version).SingleAsync()).Should().Be(versionPrimera);
        (await LeerEvidenciaAsync(segunda)).Version.Should().NotBe(versionSegunda);
        await AsignarYConfirmarAsync(_contrato);
        var vigente = (await LeerEvidenciaAsync(primera)).Version;
        vigente.Should().NotBe(versionPrimera);

        var orden = new ValidarEvidenciaInboundCommand(primera, Vistas(_formacion), versionPrimera)
        {
            PorCambioDeIdentidad = true,
            IdentidadVista = new(original),
        };
        var handler = CrearRevalidacion(tce, tce);
        (await handler.Handle(orden, CancellationToken.None)).EsFallido.Should().BeTrue();
        (await pendientes.Distinct().ToListAsync()).Should().BeEquivalentTo([primera, segunda]);
        (await handler.Handle(orden with { VersionVista = vigente }, CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await pendientes.Distinct().ToListAsync()).Should().Equal(segunda);
    }
}

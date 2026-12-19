using CaeManager.IntegrationTests.Tenants;

namespace CaeManager.Architecture.Tests;

public class InspeccionTextoPoliticaRlsTests
{
    [Theory]
    [InlineData("a OR b", true)]
    [InlineData("a or b", true)]
    [InlineData("x = 1 OR true", true)]
    [InlineData("(a)OR(b)", true)]
    [InlineData("TenantOrigenId", false)]
    [InlineData("MotivoRechazo", false)]
    [InlineData("ORDEN = 1", false)]
    [InlineData("color = 1", false)]
    [InlineData("app_ctx_tenant_id()", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void DetectaDisyuncion(string? expresion, bool esperado) =>
        Assert.Equal(esperado, InspeccionTextoPoliticaRls.TieneDisyuncion(expresion));

    [Theory]
    [InlineData("TenantId = app_ctx_tenant_id()", true)]
    [InlineData("app_ctx_tenant_id() = TenantId", true)]
    [InlineData("TenantId", false)]
    [InlineData("app_ctx_tenant_id()", false)]
    [InlineData("tenantid = app_ctx_tenant_id()", false)]
    [InlineData("TenantId = APP_CTX_TENANT_ID()", false)]
    [InlineData("TenantId = app_ctx_tenant_id() OR current_setting('x')", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void DetectaMencionDelAislamiento(string? expresion, bool esperado) =>
        Assert.Equal(esperado, InspeccionTextoPoliticaRls.MencionaElAislamiento(expresion));

    private const string Canonica = "(\"T\" = ( SELECT app_ctx_tenant_id() AS app_ctx_tenant_id))";

    [Theory]
    [InlineData(Canonica, true)]
    [InlineData("(" + Canonica + " AND (\"AutorId\" = ( SELECT app_ctx_usuario_id() AS app_ctx_usuario_id)))", true)]
    [InlineData("(" + Canonica + " AND (a IS NULL) AND (b = 1))", true)]
    [InlineData("(" + Canonica + " OR (b = 1))", false)]
    [InlineData("((" + Canonica + " AND (a = 1)) OR (b = 1))", false)]
    [InlineData("(" + Canonica + " AND ((a = 1) OR (b = 1)))", false)]
    [InlineData("((b = 1) AND (a = 1))", false)]
    [InlineData("(\"T\" = COALESCE(app_ctx_tenant_id(), \"T\"))", false)]
    [InlineData("true", false)]
    [InlineData(null, false)]
    public void DetectaSiSoloAnadeCondiciones(string? expresion, bool esperado) =>
        Assert.Equal(esperado, InspeccionTextoPoliticaRls.SoloAnadeCondiciones(Canonica, expresion));
}

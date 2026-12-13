import { expect, test } from "@playwright/test";

test("contador edita centros con versión y conserva la consulta de cuentas bancarias", async ({ page, baseURL }) => {
  const tenantId="11111111-1111-1111-1111-111111111111", businessId="22222222-2222-2222-2222-222222222222";
  const otherBusinessId="88888888-8888-8888-8888-888888888888";
  const permissions=["dashboard.read","accounting.read","accounting.configure","accounting.manual.create"];
  const user={userId:"44444444-4444-4444-4444-444444444444",tenantId,tenantKey:"TEST",username:"test",firstName:"Contador",lastName:"Prueba",roles:["ACCOUNTANT"],permissions};
  const centers=[
    {costCenterId:"55555555-5555-5555-5555-555555555555",tenantId,code:"GENERAL",name:"Administración",isActive:true,rowVersion:"AAAAAAAAAAE="},
    {costCenterId:"66666666-6666-6666-6666-666666666666",tenantId,code:"VENTAS",name:"Comercial",isActive:true,rowVersion:"AAAAAAAAAAI="},
  ];
  const writes:Array<{path:string;body:Record<string,unknown>}>=[];
  const reads:URL[]=[];
  await page.context().addCookies([{name:"auth_token",value:"e2e",url:baseURL!,httpOnly:true,sameSite:"Lax"}]);
  await page.addInitScript(({tenantId,businessId,user})=>{
    localStorage.setItem("selected_tenant_id",tenantId);localStorage.setItem("selected_business_id",businessId);
    localStorage.setItem("auth-state",JSON.stringify({state:{isAuthenticated:true,user},version:0}));
  },{tenantId,businessId,user});
  await page.route("**/api/**",async route=>{
    const url=new URL(route.request().url()),path=url.pathname;
    if(route.request().method()==="GET")reads.push(url);
    let body:unknown=[];
    if(route.request().method()==="POST"&&path.endsWith("/cost-centers")){
      const request=route.request().postDataJSON();writes.push({path,body:request});
      const row={...request,isActive:true,rowVersion:"AAAAAAAAAAY="};centers.push(row);body=row;
    }else if(route.request().method()==="PUT"){
      const request=route.request().postDataJSON();writes.push({path,body:request});
      {Object.assign(centers[0],request,{rowVersion:"AAAAAAAAAAU="});body=centers[0]}
    } else if(path==="/api/auth/me")body=user;
    else if(path.endsWith("/execution-context/tenants"))body=[{tenantId,name:"Prueba"}];
    else if(path.endsWith("/execution-context/businesses"))body=[{tenantId,businessId,name:"Sede"},{tenantId,businessId:otherBusinessId,name:"Otra sede"}];
    else if(path.endsWith("/execution-context/access"))body={tenantId,businessId:route.request().headers()["x-business-id"]??businessId,roles:user.roles,permissions};
    else if(path.endsWith("/cost-centers")){
      const search=url.searchParams.get("search")?.toLowerCase()??"",ids=url.searchParams.getAll("ids");
      const filtered=centers.filter(row=>(!search||`${row.code} ${row.name}`.toLowerCase().includes(search))&&
        (!ids.length||ids.includes(row.costCenterId)));
      const page=Number(url.searchParams.get("page")??1),pageSize=Number(url.searchParams.get("pageSize")??20);
      body={items:filtered.slice((page-1)*pageSize,page*pageSize),page,pageSize,totalCount:filtered.length,totalPages:Math.ceil(filtered.length/pageSize)};
    }
    else if(path.includes("accounting-cost-center-operation"))body=[{id:"all",code:"All",label:"Todas las operaciones"},{id:"sales",code:"Sales",label:"Ventas"},{id:"expenses",code:"Expenses",label:"Gastos"}];
    else if(path.endsWith("/readiness"))body={status:"Ready",blockingIssues:[],canEditOpeningBalances:false};
    else if(path.endsWith("/bank-accounts"))body=[{bankAccountId:"bank",accountTypeName:"Ahorros",bankName:"Banco prueba",accountNumber:"123456",displayName:"Cuenta operativa",isPrimary:true,isActive:true}];
    await route.fulfill({status:200,contentType:"application/json",body:JSON.stringify(body)});
  });
  await page.goto("/dashboard/accounting");
  await page.getByRole("button",{name:"Cuentas bancarias",exact:true}).click();
  await expect(page.getByRole("row").filter({hasText:"Cuenta operativa"})).toContainText("Ahorros · 123456");
  await expect(page.getByText("El auxiliar se selecciona al configurar la forma de pago de transferencia.",{exact:false})).toBeVisible();
  await page.getByRole("button",{name:"Centros de costo",exact:true}).click();
  await expect(page.getByText("Nuevo centro de costo",{exact:true})).toBeVisible();
  await expect(page.getByRole("combobox",{name:"Bodega de la regla"})).toHaveCount(0);
  await expect(page.getByText("Bodega opcional",{exact:true})).toHaveCount(0);
  await page.getByRole("button",{name:"Editar centro",exact:true}).first().click();
  await page.getByLabel("Nombre del centro",{exact:true}).fill("Administración central");
  await page.getByRole("button",{name:"Guardar centro",exact:true}).click();
  await expect.poll(()=>writes.length).toBe(1);
  expect(writes[0].body).toMatchObject({name:"Administración central",rowVersion:"AAAAAAAAAAE="});
  expect(writes[0].body).not.toHaveProperty("isDefault");
  expect(writes[0].body).not.toHaveProperty("parentCostCenterId");
  expect(reads.filter(url=>url.pathname.endsWith("/warehouses"))).toHaveLength(0);
  await page.getByPlaceholder("Buscar centro por código o nombre",{exact:true}).fill("VENTAS");
  await expect.poll(()=>reads.some(url=>url.searchParams.get("search")==="VENTAS")).toBe(true);
  await expect(page.getByRole("row").filter({hasText:"Administración central"})).toHaveCount(0);
  await expect(page.getByRole("row").filter({hasText:"Comercial"})).toHaveCount(1);
  await page.getByLabel("Código del centro",{exact:true}).fill("PROYECTO");
  await page.getByLabel("Nombre del centro",{exact:true}).fill("Centro compartido nuevo");
  await page.getByRole("button",{name:"Crear centro",exact:true}).click();
  await expect.poll(()=>writes.length).toBe(2);
  expect(writes[1].body).toMatchObject({tenantId,code:"PROYECTO",name:"Centro compartido nuevo"});
  expect(writes[1].body).not.toHaveProperty("businessId");
  expect(writes[1].body).not.toHaveProperty("warehouseId");
  const beforeDirectLink=reads.length;
  await page.goto("/dashboard/accounting?section=centers");
  await expect(page.getByText("Nuevo centro de costo",{exact:true})).toBeVisible();
  await expect(page.getByRole("row").filter({hasText:"Administración central"})).toHaveCount(1);
  expect(reads.slice(beforeDirectLink).filter(url=>["/accounts","/periods","/mappings","/readiness","/category-definitions"].some(suffix=>url.pathname.endsWith(suffix)))).toHaveLength(0);
  await expect(page.getByText("Iniciando Auraly",{exact:true})).toHaveCount(0);
  await page.screenshot({path:"test-results/accounting-cost-centers.png",fullPage:true});
  await page.getByRole("button",{name:"Editar centro",exact:true}).first().click();
  await page.getByLabel("Nombre del centro",{exact:true}).fill("Cambio sin guardar");
  await page.getByRole("banner").getByRole("combobox").first().click();
  await page.getByRole("button",{name:"Otra sede Espacio de trabajo",exact:true}).click();
  await expect(page.getByLabel("Nombre del centro",{exact:true})).toHaveValue("");
  await expect(page.getByRole("row").filter({hasText:"Administración central"})).toHaveCount(1);
  expect(writes).toHaveLength(2);
});

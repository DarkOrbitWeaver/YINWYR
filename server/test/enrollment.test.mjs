import { test, expect } from "vitest";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";
import { readFileSync, mkdirSync, mkdtempSync, rmSync } from "node:fs";
import { resolve } from "node:path";
import { randomBytes, createHash } from "node:crypto";
import { encodeCbor, decodeCborIntMap } from "../src/cbor.ts";

const bytes = n => new Uint8Array(randomBytes(n));
const hash = (alg, data) => new Uint8Array(createHash(alg).update(data).digest());
const hex = data => Buffer.from(data).toString("hex");
const encoder = new TextEncoder();
const fields = (...values) => encodeCbor(new Map(values.map((v, i) => [i + 1, v])));
const p256 = () => crypto.subtle.generateKey({name:"ECDSA",namedCurve:"P-256"},true,["sign","verify"]);
const publicKey = async key => new Uint8Array(await crypto.subtle.exportKey("raw",key.publicKey));
const sign = async (key,data) => new Uint8Array(await crypto.subtle.sign({name:"ECDSA",hash:"SHA-256"},key.privateKey,data));
const pq = () => crypto.subtle.generateKey("ML-DSA-44",true,["sign","verify"]);
const pqPublic = async key => new Uint8Array(await crypto.subtle.exportKey("raw-public",key.publicKey));

test("actual enrollment verifies both key proofs and commits account, credential and session atomically", async () => {
  const rp = "yinwyr.test", secret = hex(bytes(32));
  const androidOrigin = "android:apk-key-hash:" + Buffer.from(bytes(32)).toString("base64url");
  const bundle = await build({entryPoints:["src/staging.ts"],bundle:true,format:"esm",write:false,external:["cloudflare:workers"]});
  mkdirSync(resolve("../artifacts"), { recursive: true });
  const storage = mkdtempSync(resolve("../artifacts/yw-enroll-"));
  const options = await convertV4MiniflareOptions({
    host:"127.0.0.1",port:0,workers:[{name:"yw-enroll",modules:true,script:bundle.outputFiles[0].text,
      compatibilityDate:"2026-12-01",compatibilityFlags:["webcrypto_modern_algorithms"],
      bindings:{YINWYR_STAGING_ACCESS_KEY:secret,YINWYR_RP_ID:rp,YINWYR_ANDROID_ORIGIN:androidOrigin,YINWYR_ENABLE_ENROLLMENT:"true",YINWYR_ENABLE_CONTROL:"true",YINWYR_ENABLE_LINK:"true",
        YINWYR_MAX_DAILY_REQUESTS:"1000",YINWYR_ENABLE_HISTORY:"false"},
      d1Databases:{YINWYR_ACCOUNTS:"yw-enroll-db"},
      durableObjects:{YINWYR_INBOX:{className:"InboxMailbox",useSQLite:true,unsafeUniqueKey:"yw-enr-in"},
        YINWYR_HISTORY:{className:"HistoryArchive",useSQLite:true,unsafeUniqueKey:"yw-enr-hi"}}}]
  });
  const worker = new Miniflare({...options,resourcePersistencePath:storage});
  const post = (path,body,headers={}) => worker.dispatchFetch("https://"+rp+"/v1/"+path,{method:"POST",body,
    headers:{"Content-Type":"application/cbor","X-Yinwyr-Staging":secret,...headers}});
  const decoded = async r => decodeCborIntMap(new Uint8Array(await r.arrayBuffer()));
  const must = async (r,status) => { if (r.status !== status) throw new Error("Expected "+status+", received "+r.status+": "+await r.text()); return r; };
  try {
    const db = await worker.getD1Database("YINWYR_ACCOUNTS","yw-enroll");
    for(const file of ["0001_accounts.sql","0002_credentials.sql","0003_pop_nonces.sql","0004_enrollment.sql","0005_link_credentials.sql","0006_mailbox_capabilities.sql","0007_group_order.sql","0008_sibling_capabilities.sql"]){
      const sql=readFileSync(new URL("../migrations/"+file,import.meta.url),"utf8").replace(/^--.*$/gm,"");
      for(const statement of sql.split(";").map(s=>s.trim()).filter(Boolean)) await db.prepare(statement).run();
    }
    const now = Math.floor(Date.now()/1000);
    const count = async table => (await db.prepare("SELECT COUNT(*) AS n FROM "+table).first()).n;
    const make = async (handle, existingCredential = null, origin = "https://"+rp) => {
      const account=bytes(32), device=bytes(16), capHash=hash("sha256",bytes(32));
      const recovery=await pq(), admin=await pq(), mls=await pq(), archive=await pq();
      const service=await p256(), passkey=existingCredential?.passkey ?? await p256();
      const credentialId=existingCredential?.credentialId ?? bytes(32), pk=await publicKey(passkey);
      const header=encodeCbor(new Map([[1,-48],[2,[-65537,-65538]],[-65537,1001],[-65538,1]]));
      const dev=new Map([[1,device],[2,"Laptop"],[3,await publicKey(service)],[4,await pqPublic(mls)],[5,await pqPublic(archive)],[6,now]]);
      const payload=encodeCbor(new Map([[1,1],[2,account],[3,1],[4,0],[5,new Uint8Array()],[6,1],
        [7,await pqPublic(recovery)],[8,await pqPublic(admin)],[9,handle],[10,dev],[14,false],[15,0],[16,0],[17,now]]));
      const aad=new Uint8Array(49);aad.set(encoder.encode("yinwyr-control-v1"));aad.set(account,17);
      const signature=new Uint8Array(await crypto.subtle.sign("ML-DSA-44",recovery.privateKey,encodeCbor(["Signature1",header,aad,payload])));
      const genesis=new Uint8Array([0xd2,...encodeCbor([header,new Map(),payload,signature])]);
      const binding=hash("sha384",encodeCbor([genesis,capHash]));
      const start=await decoded(await must(await post("auth/start",fields("register",account,binding)),200));
      const nonce=start.get(2);
      const clientData=(type,c,clientOrigin=origin)=>encoder.encode(JSON.stringify({type,challenge:Buffer.from(c).toString("base64url"),origin:clientOrigin}));
      const rpHash=hash("sha256",encoder.encode(rp));
      const cose=encodeCbor(new Map([[1,2],[3,-7],[-1,1],[-2,pk.slice(1,33)],[-3,pk.slice(33)]]));
      const authCreate=new Uint8Array(55+credentialId.length+cose.length);
      authCreate.set(rpHash);authCreate[32]=0x45;new DataView(authCreate.buffer).setUint16(53,credentialId.length);
      authCreate.set(credentialId,55);authCreate.set(cose,55+credentialId.length);
      const attestation=encodeCbor(new Map([["fmt","none"],["authData",authCreate],["attStmt",new Map()]]));
      const createData=clientData("webauthn.create",nonce);
      const getChallenge=hash("sha256",encodeCbor(["yinwyr-enroll-assertion-v1",nonce,binding,credentialId]));
      const getData=clientData("webauthn.get",getChallenge);
      const auth=new Uint8Array(37);auth.set(rpHash);auth[32]=5;
      const getSig=await sign(passkey,new Uint8Array([...auth,...hash("sha256",getData)]));
      const deviceSig=await sign(service,encodeCbor(["yinwyr-enroll-device-v1",nonce,binding,credentialId,pk]));
      const body=new Map([[1,start.get(1)],[2,genesis],[3,capHash],[4,attestation],[5,createData],[6,auth],[7,getData],[8,getSig],[9,deviceSig]]);
      return {body,account,device,passkey,service,credentialId,genesis,nonce,clientData,auth,admin,recovery,header};
    };

    const a=await make("real_alice");
    const attempt=(f,k,v)=>post("accounts",encodeCbor(new Map(f.body).set(k,v)));
    await must(await attempt(a,3,bytes(32)),401);
    await must(await attempt(a,5,a.clientData("webauthn.create",a.nonce,"https://wrong.invalid")),400);
    await must(await attempt(a,8,bytes(64)),401);
    await must(await attempt(a,9,bytes(64)),401);
    expect(await count("accounts")).toBe(0);
    expect(await count("passkeys")).toBe(0);
    const first=await post("accounts",encodeCbor(a.body));
    const session=await decoded(await must(first,200));
    expect(session.get(1)).toEqual(hash("sha384",a.genesis));
    expect(session.get(2)).toMatch(/^[a-f0-9]{64}$/);
    expect(await count("accounts")).toBe(1);
    expect(await count("devices")).toBe(1);
    expect(await count("control_log")).toBe(1);
    expect(await count("passkeys")).toBe(1);
    expect(await count("sessions")).toBe(1);
    await must(await post("accounts",encodeCbor(a.body)),401);

    const duplicate=await make("real_bob",a);
    await must(await post("accounts",encodeCbor(duplicate.body)),409);
    expect(await count("accounts")).toBe(1);
    expect(await count("devices")).toBe(1);
    expect(await count("control_log")).toBe(1);
    expect(await count("sessions")).toBe(1);
    expect((await db.prepare("SELECT used FROM challenges WHERE challenge_id=?").bind(duplicate.body.get(1)).first()).used).toBe(0);

    const expired=await make("expired_user");
    await db.prepare("UPDATE challenges SET expires_at=0 WHERE challenge_id=?").bind(expired.body.get(1)).run();
    await must(await post("accounts",encodeCbor(expired.body)),401);

    const b=await make("real_bob");
    const results=await Promise.all([post("accounts",encodeCbor(b.body)),post("accounts",encodeCbor(b.body))]);
    expect(results.filter(r=>r.status===200)).toHaveLength(1);
    expect(results.filter(r=>r.status===401||r.status===409)).toHaveLength(1);
    expect(await count("accounts")).toBe(2);
    expect(await count("sessions")).toBe(2);

    // A lost registration response must be recoverable through ordinary credential authentication.
    const login=await decoded(await must(await post("auth/start",fields("login",a.account)),200));
    const data=a.clientData("webauthn.get",login.get(2));
    const loginSig=await sign(a.passkey,new Uint8Array([...a.auth,...hash("sha256",data)]));
    const loginBody=encodeCbor(new Map([[1,login.get(1)],[2,a.credentialId],[4,a.auth],[5,data],[6,loginSig],
      [7,a.account],[8,a.device],[9,await sign(a.service,login.get(2))]]));
    expect((await decoded(await must(await post("auth/finish",loginBody),200))).get(2)).toBe("linked");

    // A pre-commit interruption must not require a replacement passkey or recovery identity.
    const binding = hash("sha384", encodeCbor([expired.genesis, expired.body.get(3)]));
    const fresh = await decoded(await must(await post("auth/start", fields("register", expired.account, binding)), 200));
    const freshNonce = fresh.get(2), originalId = expired.body.get(1);
    const freshData = expired.clientData("webauthn.get", hash("sha256", encodeCbor([
      "yinwyr-enroll-assertion-v1", freshNonce, binding, expired.credentialId])));
    const freshSig = await sign(expired.passkey, new Uint8Array([...expired.auth, ...hash("sha256", freshData)]));
    const freshDevice = await sign(expired.service, encodeCbor(["yinwyr-enroll-device-v1", freshNonce, binding,
      expired.credentialId, await publicKey(expired.passkey)]));
    const retry = new Map(expired.body).set(1, fresh.get(1)).set(7, freshData).set(8, freshSig).set(9, freshDevice).set(10, originalId);
    await must(await post("accounts", encodeCbor(new Map(retry).set(10, duplicate.body.get(1)))), 401);
    await must(await post("accounts", encodeCbor(new Map(retry).set(8, expired.body.get(8)))), 401);
    await must(await post("accounts", encodeCbor(new Map(retry).set(9, expired.body.get(9)))), 401);
    expect(await count("accounts")).toBe(2);
    const resumed = await decoded(await must(await post("accounts", encodeCbor(retry)), 200));
    expect(resumed.get(1)).toEqual(hash("sha384", expired.genesis));
    expect(await count("accounts")).toBe(3);
    expect(await count("passkeys")).toBe(3);
    expect((await db.prepare("SELECT used FROM challenges WHERE challenge_id=?").bind(originalId).first()).used).toBe(1);
    await must(await post("accounts", encodeCbor(retry)), 401);

    const unknown = await make("native_unknown", null, "android:apk-key-hash:" + Buffer.from(bytes(32)).toString("base64url"));
    await must(await post("accounts", encodeCbor(unknown.body)), 400);
    const native = await make("native_valid", null, androidOrigin);
    // A registration cannot mix allowed origins between creation and proof.
    await must(await attempt(native,5,native.clientData("webauthn.create",native.nonce,"https://"+rp)),401);
    await must(await post("accounts",encodeCbor(native.body)),200);
    const nativeLogin=await decoded(await must(await post("auth/start",fields("login",native.account)),200));
    const nativeData=native.clientData("webauthn.get",nativeLogin.get(2));
    const nativeSig=await sign(native.passkey,new Uint8Array([...native.auth,...hash("sha256",nativeData)]));
    const nativeBody=encodeCbor(new Map([[1,nativeLogin.get(1)],[2,native.credentialId],[4,native.auth],[5,nativeData],[6,nativeSig],
      [7,native.account],[8,native.device],[9,await sign(native.service,nativeLogin.get(2))]]));
    expect((await decoded(await must(await post("auth/finish",nativeBody),200))).get(2)).toBe("linked");
    expect(await count("accounts")).toBe(4);

    const aid=hex(a.account), token=session.get(2);
    const control = async (record, head, cap) => {
      const f=new Map([[1,a.account],[2,head],[3,record]]);
      if(cap) f.set(5,cap);
      const body=encodeCbor(f), time=Math.floor(Date.now()/1000), nonce=hex(bytes(16));
      const proof=encoder.encode(["YINWYR-POP-V1","POST","/v1/control",time,nonce,hex(hash("sha256",body)),
        hex(hash("sha256",Buffer.from(token,"hex")))].join("\n"));
      return post("control",body,{Authorization:"Bearer "+token,
        "X-Yinwyr-Proof":[time,nonce,Buffer.from(await sign(a.service,proof)).toString("base64url")].join(".")});
    };
    const readHead=async()=> (await db.prepare("SELECT head_digest,sequence,handle FROM accounts WHERE account_id=?").bind(aid).first());
    const roster=async()=> (await db.prepare("SELECT device_id,is_revoked,write_cap_hash FROM devices WHERE account_id=?").bind(aid).all()).results;
    const next=async(op,seq,head,extras=[],signer=a.admin,admin=a.admin,handle="real_alice")=>{
      const payload=encodeCbor(new Map([[1,op],[2,a.account],[3,1],[4,seq],[5,head],[6,1],
        [7,await pqPublic(a.recovery)],[8,await pqPublic(admin)],[9,handle],[17,now],...extras]));
      const aad=new Uint8Array(49);aad.set(encoder.encode("yinwyr-control-v1"));aad.set(a.account,17);
      const signature=new Uint8Array(await crypto.subtle.sign("ML-DSA-44",signer.privateKey,
        encodeCbor(["Signature1",a.header,aad,payload])));
      return new Uint8Array([0xd2,...encodeCbor([a.header,new Map(),payload,signature])]);
    };
    const head0=hash("sha384",a.genesis), cap=hash("sha256",bytes(32));
    const newDevice=bytes(16), service2=await p256();
    const dev2=new Map([[1,newDevice],[2,"Phone"],[3,await publicKey(service2)],
      [4,await pqPublic(await pq())],[5,await pqPublic(await pq())],[6,now]]);
    const add=await next(2,1,head0,[[10,dev2],[18,cap]]);
    await must(await control(await next(2,1,head0,[[10,dev2],[18,cap]],a.recovery),head0),403);
    await must(await control(await next(2,1,head0,[[10,dev2]]),head0),400);
    await must(await control(add,head0,bytes(32)),400);
    await must(await control(await next(3,1,head0,[[11,a.device]]),head0),400);
    expect((await readHead()).sequence).toBe(0);
    expect(await roster()).toHaveLength(1);
    expect((await decoded(await must(await control(add,head0),200))).get(1)).toEqual(hash("sha384",add));
    expect((await roster()).find(d=>d.device_id===hex(newDevice)).write_cap_hash).toBe(hex(cap));
    const head1=hash("sha384",add);
    const linkBinding=hash("sha384",encodeCbor(["yinwyr-link-enrollment-v1",a.account,newDevice,head1]));
    const linkChallenge=await decoded(await must(await post("auth/start",fields("link",a.account,linkBinding)),200));
    const linkedPasskey=await p256(), linkedId=bytes(32), linkedPub=await publicKey(linkedPasskey);
    const linkCose=encodeCbor(new Map([[1,2],[3,-7],[-1,1],[-2,linkedPub.slice(1,33)],[-3,linkedPub.slice(33)]]));
    const linkCreateAuth=new Uint8Array(55+linkedId.length+linkCose.length);
    linkCreateAuth.set(hash("sha256",encoder.encode(rp)));linkCreateAuth[32]=0x45;
    new DataView(linkCreateAuth.buffer).setUint16(53,linkedId.length);linkCreateAuth.set(linkedId,55);
    linkCreateAuth.set(linkCose,55+linkedId.length);
    const linkAttestation=encodeCbor(new Map([["fmt","none"],["authData",linkCreateAuth],["attStmt",new Map()]]));
    const linkCreateData=a.clientData("webauthn.create",linkChallenge.get(2));
    const linkProof=async(ch,original)=>{
      const nonce=ch.get(2),getData=a.clientData("webauthn.get",hash("sha256",encodeCbor(["yinwyr-link-assertion-v1",nonce,linkBinding,linkedId])));
      const auth=new Uint8Array(37);auth.set(hash("sha256",encoder.encode(rp)));auth[32]=5;
      const sig=await sign(linkedPasskey,new Uint8Array([...auth,...hash("sha256",getData)]));
      const pop=await sign(service2,encodeCbor(["yinwyr-link-device-v1",nonce,linkBinding,linkedId,linkedPub]));
      const f=new Map([[1,ch.get(1)],[2,a.account],[3,newDevice],[4,head1],[5,linkAttestation],[6,linkCreateData],
        [7,auth],[8,getData],[9,sig],[10,pop]]);
      if(original)f.set(11,original);
      return f;
    };
    const initialLink=await linkProof(linkChallenge);
    await must(await post("link/enroll",encodeCbor(new Map(initialLink).set(10,bytes(64)))),401);
    await must(await post("link/enroll",encodeCbor(new Map(initialLink).set(9,bytes(64)))),401);
    expect(await count("linked_credentials")).toBe(0);
    await db.prepare("UPDATE challenges SET expires_at=0 WHERE challenge_id=?").bind(linkChallenge.get(1)).run();
    await must(await post("link/enroll",encodeCbor(initialLink)),401);
    const freshLink=await decoded(await must(await post("auth/start",fields("link",a.account,linkBinding)),200));
    const retryLink=await linkProof(freshLink,linkChallenge.get(1));
    const linkResults=await Promise.all([post("link/enroll",encodeCbor(retryLink)),post("link/enroll",encodeCbor(retryLink))]);
    expect(linkResults.filter(r=>r.status===200)).toHaveLength(1);
    expect(linkResults.filter(r=>[401,403,409].includes(r.status))).toHaveLength(1);
    const linkedSession=await decoded(linkResults.find(r=>r.status===200));
    expect(linkedSession.get(2)).toBe("linked");
    expect(await count("linked_credentials")).toBe(1);
    expect(await count("passkeys")).toBe(5);
    const loginNew=async()=>{
      const ch=await decoded(await must(await post("auth/start",fields("login",a.account)),200));
      const data=a.clientData("webauthn.get",ch.get(2));
      const auth=new Uint8Array(37);auth.set(hash("sha256",encoder.encode(rp)));auth[32]=5;
      return post("auth/finish",encodeCbor(new Map([[1,ch.get(1)],[2,linkedId],[4,auth],[5,data],
        [6,await sign(linkedPasskey,new Uint8Array([...auth,...hash("sha256",data)]))],[7,a.account],[8,newDevice],[9,await sign(service2,ch.get(2))]])));
    };
    await must(await loginNew(),200);

    await must(await control(add,head0),409);
    const otherAdmin=await pq(), otherPub=await pqPublic(otherAdmin);
    const acceptMessage=encodeCbor(new Map([[1,"yinwyr-admin-accept-v1"],[2,a.account],[3,1],[4,2],[5,head1]]));
    const acceptance=new Uint8Array(await crypto.subtle.sign("ML-DSA-44",otherAdmin.privateKey,acceptMessage));
    await must(await control(await next(4,2,head1,[[12,otherPub],[13,bytes(2420)]]),head1),400);
    const transfer=await next(4,2,head1,[[12,otherPub],[13,acceptance]]);
    await must(await control(transfer,head1),200);
    const head2=hash("sha384",transfer);
    await must(await control(await next(3,3,head2,[[11,newDevice]],a.admin,otherAdmin),head2),403);
    const revoke=await next(3,3,head2,[[11,newDevice]],otherAdmin,otherAdmin);
    const rename=await next(5,3,head2,[],otherAdmin,otherAdmin,"alice_renamed");
    // Competing successors share a predecessor; exactly one atomic transaction wins.
    const competing=await Promise.all([control(revoke,head2),control(rename,head2)]);
    expect(competing.map(r=>r.status).sort()).toEqual([200,409]);
    const winner=await readHead();
    expect(winner.sequence).toBe(3);
    if(winner.head_digest===hex(hash("sha384",revoke))){
      expect((await roster()).find(d=>d.device_id===hex(newDevice)).is_revoked).toBe(1);
      expect(winner.handle).toBe("real_alice");
    }else{
      expect(winner.head_digest).toBe(hex(hash("sha384",rename)));
      expect((await roster()).find(d=>d.device_id===hex(newDevice)).is_revoked).toBe(0);
      expect(winner.handle).toBe("alice_renamed");
    }
    expect((await db.prepare("SELECT COUNT(*) AS n FROM control_log WHERE account_id=?").bind(aid).first()).n).toBe(4);
    if(winner.handle==="alice_renamed"){
      const head3=hash("sha384",rename);
      await must(await control(await next(3,4,head3,[[11,newDevice]],otherAdmin,otherAdmin,"alice_renamed"),head3),200);
    }
    expect((await db.prepare("SELECT COUNT(*) AS n FROM sessions WHERE device_id=?").bind(hex(newDevice)).first()).n).toBe(0);
    expect((await db.prepare("SELECT revoked FROM passkeys WHERE credential_hash=?").bind(hex(hash("sha256",linkedId))).first()).revoked).toBe(1);
    await must(await loginNew(),401);


  } finally { await worker.dispose(); rmSync(storage,{recursive:true,force:true}); }
},30000);

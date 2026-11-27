import pathlib,subprocess
root=pathlib.Path(r"C:\Users\pboru\Documents\Projects\OpenFill-SelfChatSteering-Current-20261110")
rel="Directory.Build.props"
b=subprocess.check_output(["git","-C",str(root),"show","HEAD:"+rel])
s=b.decode("utf-8")
old=["<OpenFillVersion>1.62</OpenFillVersion>","<OpenFillVersionDate>2026-11-11T22:20</OpenFillVersionDate>"]
new=["<OpenFillVersion>1.63</OpenFillVersion>","<OpenFillVersionDate>2026-11-12T15:43</OpenFillVersionDate>"]
for a,z in zip(old,new):
    if s.count(a)!=1:raise SystemExit("NOT_UNIQUE "+a)
    s=s.replace(a,z)
sha=subprocess.check_output(["git","-C",str(root),"hash-object","-w","--stdin"],input=s.encode("utf-8")).decode().strip()
subprocess.check_call(["git","-C",str(root),"update-index","--cacheinfo",f"100644,{sha},{rel}"])
print("VERSION_STAGED_ONLY",sha)
w=root/rel
work=w.read_text(encoding="utf-8-sig")
work=work.replace("<OpenFillVersion>1.60</OpenFillVersion>","<OpenFillVersion>1.63</OpenFillVersion>").replace("<OpenFillVersionDate>2026-11-10T21:36</OpenFillVersionDate>","<OpenFillVersionDate>2026-11-12T15:43</OpenFillVersionDate>")
w.write_text(work,encoding="utf-8")

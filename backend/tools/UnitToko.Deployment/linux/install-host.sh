#!/usr/bin/env bash
# One-time host setup for Unit Toko on Ubuntu 24.04 x64. Run as root. Idempotent: rerunning keeps existing
# accounts, passwords and data. Installs only: the ASP.NET Core runtime (into /opt/unittoko/dotnet, not a system
# package) and MongoDB server + mongosh from MongoDB's signed apt repository. Touches no other service.
set -euo pipefail

DOTNET_VERSION=10.0.16
DOTNET_URL=https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/$DOTNET_VERSION/aspnetcore-runtime-$DOTNET_VERSION-linux-x64.tar.gz
DOTNET_SHA512=83b3fb5c730d118e3dfc23b3ec3bc52b3340bf793a73ed16c1e4d15fc8baf85ebe4b4d52f5ca2dc542dda67a55c060bc8911204ba2f3217d4b644b966cf1aa72
MONGO_VERSION=8.2.12
DATABASE=${DATABASE:-unit_toko_vps}

[ "$(id -u)" = 0 ] || { echo "run as root"; exit 1; }

# Service account and directories.
id unittoko >/dev/null 2>&1 || useradd --system --home-dir /var/lib/unittoko --shell /usr/sbin/nologin unittoko
install -d -o root -g root -m 0755 /opt/unittoko /opt/unittoko/api /opt/unittoko/worker /opt/unittoko/web
install -d -o unittoko -g unittoko -m 0700 /var/lib/unittoko
install -d -o root -g root -m 0700 /etc/unittoko

# .NET runtime, hash-checked before unpacking.
if ! /opt/unittoko/dotnet/dotnet --list-runtimes 2>/dev/null | grep -q "Microsoft.AspNetCore.App $DOTNET_VERSION "; then
  tmp=$(mktemp -d)
  curl -fsSL "$DOTNET_URL" -o "$tmp/aspnetcore.tar.gz"
  echo "$DOTNET_SHA512  $tmp/aspnetcore.tar.gz" | sha512sum -c -
  install -d -m 0755 /opt/unittoko/dotnet
  tar -xzf "$tmp/aspnetcore.tar.gz" -C /opt/unittoko/dotnet
  chown -R root:root /opt/unittoko/dotnet
  rm -rf "$tmp"
fi
/opt/unittoko/dotnet/dotnet --list-runtimes

# MongoDB from the official repository (the 8.2 channel is signed with the 8.0 release key).
if ! dpkg -s mongodb-org-server >/dev/null 2>&1; then
  curl -fsSL https://pgp.mongodb.com/server-8.0.asc | gpg --dearmor -o /usr/share/keyrings/mongodb-server-8.0.gpg
  echo "deb [ arch=amd64 signed-by=/usr/share/keyrings/mongodb-server-8.0.gpg ] https://repo.mongodb.org/apt/ubuntu noble/mongodb-org/8.2 multiverse" \
    > /etc/apt/sources.list.d/mongodb-org-8.2.list
  apt-get update -o Dir::Etc::sourcelist=sources.list.d/mongodb-org-8.2.list -o Dir::Etc::sourceparts=- -o APT::Get::List-Cleanup=0
  DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends "mongodb-org-server=$MONGO_VERSION" mongodb-mongosh
  apt-mark hold mongodb-org-server mongodb-mongosh
fi

# Single-node replica set on loopback only, with access control from its first start (keyfile is required for auth on
# a replica set). The first user is created through the localhost exception, so mongod never runs without auth.
if [ ! -f /var/lib/mongodb/unittoko.keyfile ]; then
  (umask 077; openssl rand -base64 756 > /var/lib/mongodb/unittoko.keyfile)
  chown mongodb:mongodb /var/lib/mongodb/unittoko.keyfile; chmod 0400 /var/lib/mongodb/unittoko.keyfile
fi
write_conf() {
  cat > /etc/mongod.conf <<EOF
storage:
  dbPath: /var/lib/mongodb
systemLog:
  destination: file
  logAppend: true
  path: /var/log/mongodb/mongod.log
net:
  port: 27017
  bindIp: 127.0.0.1
processManagement:
  timeZoneInfo: /usr/share/zoneinfo
replication:
  replSetName: unitToko
security:
  authorization: enabled
  keyFile: /var/lib/mongodb/unittoko.keyfile
EOF
}
# Passwords reach mongosh only through its environment, read inside --eval, never through argv.
mongo() { mongosh --quiet --host 127.0.0.1 --port 27017 "$@"; }

# Guarded on the app password, written last; the admin password is stored before its user exists, so an interrupted run resumes.
if [ ! -f /etc/unittoko/mongo-app.pass ]; then
  write_conf
  systemctl enable mongod; systemctl restart mongod
  for _ in $(seq 1 30); do mongo --eval 'db.runCommand({ping:1}).ok' >/dev/null 2>&1 && break; sleep 1; done
  # hello needs no authentication; rs.initiate is allowed through the localhost exception before the first user exists.
  mongo --eval 'db.hello().setName || rs.initiate({_id:"unitToko", members:[{_id:0, host:"127.0.0.1:27017"}]}).ok'
  for _ in $(seq 1 30); do [ "$(mongo --eval 'db.hello().isWritablePrimary')" = true ] && break; sleep 1; done
  umask 077
  [ -f /etc/unittoko/mongo-admin.pass ] || openssl rand -hex 24 > /etc/unittoko/mongo-admin.pass
  admin=$(cat /etc/unittoko/mongo-admin.pass); app=$(openssl rand -hex 24)
  # The first user closes the localhost exception; the app user is then created (or reset) authenticated as that admin.
  ADMIN_PASS=$admin APP_PASS=$app DATABASE=$DATABASE mongo --eval '
    const a = db.getSiblingDB("admin");
    try { a.auth("admin", process.env.ADMIN_PASS); } catch (e) {
      a.createUser({user:"admin", pwd:process.env.ADMIN_PASS, roles:["root"]});
      a.auth("admin", process.env.ADMIN_PASS);
    }
    const roles = [{role:"readWrite", db:process.env.DATABASE}, {role:"dbAdmin", db:process.env.DATABASE}];
    if (a.getUser("unittoko")) a.updateUser("unittoko", {pwd:process.env.APP_PASS, roles});
    else a.createUser({user:"unittoko", pwd:process.env.APP_PASS, roles});'
  printf '%s\n' "$app" > /etc/unittoko/mongo-app.pass
fi
for _ in $(seq 1 30); do mongo --eval 'db.runCommand({ping:1}).ok' >/dev/null 2>&1 && break; sleep 1; done
ADMIN_PASS=$(cat /etc/unittoko/mongo-admin.pass) mongo --eval '
  db.getSiblingDB("admin").auth("admin", process.env.ADMIN_PASS);
  print("mongo", db.version(), "primary:", db.hello().isWritablePrimary, "set:", db.hello().setName)'
ss -ltn | grep ':27017 '

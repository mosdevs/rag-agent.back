const admin = db.getSiblingDB('admin');
admin.auth('cra_admin', require('fs').readFileSync('/run/secrets/mongo_admin_password', 'utf8').trim());
try {
    const current = rs.status();
    if (current.set !== 'rs0') throw new Error('Unexpected replica set');
} catch (error) {
    if (error.code !== 94) throw error;
    rs.initiate({ _id: 'rs0', members: [{ _id: 0, host: 'mongodb:27017' }] });
}
for (let attempt = 0; attempt < 60; attempt++) {
    if (admin.runCommand({ hello: 1 }).isWritablePrimary) break;
    if (attempt === 59) throw new Error('Replica set did not elect a primary');
    sleep(1000);
}
for (const [name, secret] of [['cra_chat', '/run/secrets/chat_mongo_password'], ['cra_files', '/run/secrets/file_mongo_password']]) {
    const serviceDb = db.getSiblingDB(name);
    if (!serviceDb.getUser(name)) {
        serviceDb.createUser({ user: name, pwd: require('fs').readFileSync(secret, 'utf8').trim(), roles: [{ role: 'readWrite', db: name }] });
    }
}

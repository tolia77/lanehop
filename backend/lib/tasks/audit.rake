# Defines the audit:seed rake task, invoked by the audit_init service in
# docker-compose.audit.yml: `./bin/rails audit:seed`
namespace :audit do
  desc "Load the idempotent audit seed (admin user + 2 devices + active subscription). " \
       "Run by the audit_init service in docker-compose.audit.yml after db:prepare + db:seed."
  task seed: :environment do
    load Rails.root.join("db/seeds/audit.rb")
  end
end

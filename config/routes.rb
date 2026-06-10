Rails.application.routes.draw do
  resources :permissions_groups, path: "permissions-groups"
  get "device-shares/me", to: "device_shares#me", as: :device_shares_me
  resources :device_shares, path: "device-shares"
  mount ActionCable.server => "/cable"
  get "devices/me", to: "devices#me"
  resources :devices
  resources :users
  resources :scenarios do
    member do
      get  :policy_preview, path: "policy-preview"
      post :duplicate
    end
  end

  # Phase 23 / Plan 23-06 (AI-01): POST /scenarios/drafts → Scenarios::DraftsController#create.
  # Sibling namespace block — must NOT nest inside `resources :scenarios` (that would
  # mount under `/scenarios/:scenario_id/drafts`, which the frontend contract rejects).
  # Path is top-level (no `/api` prefix — matches existing route conventions, D-04).
  namespace :scenarios do
    post :drafts, to: "drafts#create"
  end

  resources :scenario_runs, only: %i[index show destroy], path: "scenario-runs" do
    collection do
      delete "destroy-all", action: :destroy_all
    end
  end

  namespace :admin do
    get "ai-usage", to: "ai_usage#index"
    get "scenario-runs", to: "scenario_runs#index"

    # Admin subscription management (Phase 40 — ADMIN-01/02/03/04)
    # Bare /:id PATCH/DELETE paths (no /:id/override or /:id/cancel sub-paths).
    resources :subscriptions, only: [:index] do
      member do
        patch  "", action: "override"
        delete "", action: "cancel"
        get    :billing_history, path: "billing-history"
      end
    end
  end

  post "auth/login"
  post "auth/register"
  post "auth/logout"
  post "auth/refresh"

  get "turn-credentials", to: "turn_credentials#show"

  resources :plans, only: [:index]

  resources :subscriptions, only: [] do
    collection do
      post :checkout
      get  :status
      get  :usage
      delete :cancel
      post :upgrade_downgrade, path: "upgrade-downgrade"
    end
  end

  post "liqpay/callback", to: "liqpay_callbacks#create"

  # Define your application routes per the DSL in https://guides.rubyonrails.org/routing.html

  # Reveal health status on /up that returns 200 if the app boots with no exceptions, otherwise 500.
  # Can be used by load balancers and uptime monitors to verify that the app is live.
  get "up" => "rails/health#show", as: :rails_health_check

  # Defines the root path route ("/")
  # root "posts#index"
end

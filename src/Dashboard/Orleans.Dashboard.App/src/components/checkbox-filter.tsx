import React from 'react';

interface Settings {
  systemGrainsHidden: boolean;
  dashboardGrainsHidden: boolean;
}

interface CheckboxFilterProps {
  preference: 'system' | 'dashboard';
  settings: Settings;
  onChange: (newSettings: Partial<Settings>) => void;
}

interface CheckboxFilterState {
  hidden: boolean;
}

export default class CheckboxFilter extends React.Component<CheckboxFilterProps, CheckboxFilterState> {
  constructor(props: CheckboxFilterProps) {
    super(props);
    this.state = {
      hidden:
        this.props.preference === 'system'
          ? this.props.settings.systemGrainsHidden
          : this.props.settings.dashboardGrainsHidden
    };
    this.handleChangeFilter = this.handleChangeFilter.bind(this);
  }

  handleChangeFilter(e: React.MouseEvent<HTMLAnchorElement>) {
    // Prevent link navigation.
    e.preventDefault();

    const hidden = e.currentTarget.dataset.visibility === 'hidden';
    const newSettings: Partial<Settings> = {
      [this.props.preference === 'system'
        ? 'systemGrainsHidden'
        : 'dashboardGrainsHidden']: hidden
    };
    this.props.onChange(newSettings);
    this.setState({ hidden });
  }

  render() {
    return (
      <div className="btn-group btn-group-sm" role="group">
        <a
          href="#/"
          className={this.state.hidden ? 'btn btn-default' : 'btn btn-primary'}
          data-visibility="visible"
          onClick={this.handleChangeFilter}
        >
          Visible
        </a>
        <a
          href="#/"
          className={this.state.hidden ? 'btn btn-primary' : 'btn btn-default'}
          data-visibility="hidden"
          onClick={this.handleChangeFilter}
        >
          Hidden
        </a>
      </div>
    );
  }
}
